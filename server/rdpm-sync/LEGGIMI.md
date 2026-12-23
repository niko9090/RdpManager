# rdpm-sync — server di sincronizzazione di RdpManager (e registro della VPN)

Un piccolo server (ASP.NET Core, .NET 8, SQLite, nessun servizio esterno) con account e login. Chi entra con
**lo stesso account** vede le stesse connessioni, cartelle e profili di credenziali in RdpManager. Dalla 1.1 è anche
il **registro della VPN**: l'utente si registra dall'app, il suo PC chiede la VPN e il server lo aggiunge a WireGuard
da solo (nessuno script da lanciare sul Synology).

**Il server non vede mai niente in chiaro**: RdpManager cifra il documento (formato `.rdpm`) sul PC, con una
chiave ricavata dalla password dell'account, e manda al server solo il blocco cifrato. Anche la password non
arriva mai al server: arriva un segreto derivato da essa. Se si perde la password dell'account, i dati non si
recuperano (il server non può aiutare). La **chiave privata WireGuard** nasce e resta sul PC: al server va solo la
chiave pubblica. Il contratto per chi scrive il cliente è in `docs/sync-server-api.md`.

## Come sta insieme sul Synology (DSM 7.1.1)

- Il kernel 4.4 di DSM 7.1 non ha il modulo WireGuard: il tunnel è `wireguard-go` (userspace) nel contenitore
  `wireguard` (`server/wireguard-synology`). Serve il pacchetto **Docker** di DSM (con `docker-compose` 1.28).
- `rdpm-sync` gira in un secondo contenitore **nella rete del contenitore `wireguard`**
  (`network_mode: "container:wireguard"`): ascolta anche su `10.66.0.1:8787` (per i PC già in VPN) e sulla porta 8787
  che il contenitore wireguard pubblica **solo su 127.0.0.1 del Synology**.
- Condivide con `wireguard` due cartelle: `../wireguard/config` (`wg0.conf` e `server.pub`) e `../wireguard/run`
  (il socket di `wireguard-go`, col quale il comando `wg set` aggiunge/toglie i PC **senza riavviare il tunnel**).
  Nell'immagine c'è solo `wireguard-tools` (il comando `wg`): niente moduli del kernel; il contenitore è root ma con
  `cap_drop: ALL`.
- Il server scrive in `wg0.conf` solo un blocco tra i marcatori `# --- rdpm-sync: inizio ... ---` / `fine blocco`:
  i peer aggiunti a mano con `aggiungi-pc.sh` restano dove sono e i loro indirizzi non vengono riassegnati.
  All'avvio il server riallinea `wg0.conf` e il tunnel al suo database (i peer di account eliminati spariscono).
- **I PC senza VPN** (la prima registrazione) non raggiungono `10.66.0.1`: arrivano da Internet su **HTTPS**,
  attraverso il proxy Caddy (`caddy-rdpm`, porta 8443) che inoltra a `http://localhost:8787`. Nell'app si scrive
  `https://<tuo-dominio>:8443` (il dominio di `config/locale.json`).

## Messa in opera sul Synology (automatica)

Dal PC, con `config/locale.json` compilato (vedi «Configurazione locale» in fondo: alias SSH del NAS con `sudo` senza password, dominio con DNS verso l'IP di casa):

```powershell
pwsh server/deploy-synology.ps1
```

Lo script (ripetibile, si può rilanciare per aggiornare) fa tutto da solo:
- installa il pacchetto Docker di DSM se manca;
- copia `server/wireguard-synology` in `/volume1/docker/wireguard`, `server/rdpm-sync` (senza `bin/obj`) in
  `/volume1/docker/rdpm-sync` e `server/caddy-synology` in `/volume1/docker/caddy`; `config/`, `data/` e `.env`
  già presenti sul NAS non vengono toccati;
- se mancano, genera le chiavi del server WireGuard (`prima-generazione.sh`) e crea `.env` con una chiave admin
  casuale di 40 caratteri e un `RDPM_SYNC_REGISTRATION_CODE` casuale di 32 (un `.env` esistente non è mai
  sovrascritto: si aggiungono solo le chiavi vuote o mancanti);
- avvia `wireguard`, `rdpm-sync` e `caddy-rdpm` con `restart: unless-stopped`, e installa
  `/usr/local/etc/rc.d/S99rdpm-avvio.sh` (da `wireguard-synology/scripts/avvio-nas.sh`): al riavvio del NAS Docker
  riparte i contenitori prima che esista `/dev/net/tun`, `wireguard` esce subito e `rdpm-sync` con lui (il proxy
  risponde 502 e nessuno può accedere). Lo script aspetta Docker e `/dev/net/tun`, li riaccende e controlla
  `/health`; scrive in `/var/log/rdpm-avvio.log`. A mano: `sudo sh /usr/local/etc/rc.d/S99rdpm-avvio.sh adesso`;
- **HTTPS pubblico**: `caddy-rdpm` ascolta su **8443** (host) e inoltra a `127.0.0.1:8787`, con il certificato
  Let's Encrypt del tuo dominio che DSM già gestisce e rinnova (cartella in `/usr/syno/etc/certificate/_archive`,
  montata in sola lettura; Caddy lo rilegge ogni 12 ore). Le porte 80/443 restano a DSM, nessuna regola nel proxy
  inverso di DSM;
- apre sul router, via **UPnP**, TCP 8443 e UDP 51820 verso il Synology (se il router non supporta UPnP lo script
  avvisa: va inoltrata a mano);
- verifica `/health` (locale e via HTTPS) e `wg show wg0` dentro `rdpm-sync`, poi stampa l'ultima riga
  `REGISTRATION_CODE=...`: è il codice che l'app chiede una volta alla registrazione (si rilegge anche in
  `/volume1/docker/rdpm-sync/.env`). Non va nel repository.

Prova da fuori LAN: `curl https://<tuo-dominio>:8443/health`. Con un'altra porta cambia anche
`SyncHttp.PublicServerUrl` nel client (nella finestra dell'account l'indirizzo si può scrivere a mano).
Prova completa: dall'app, *Strumenti -> Account e sincronizzazione -> Registrati*; a fine registrazione la VPN è
accesa e `sudo /usr/local/bin/docker exec rdpm-sync wg show wg0` mostra il nuovo peer con un «latest handshake».

**File di configurazione per i client (`.rdpmconfig`)**: invece di far compilare campi, si consegna un file con i valori veri del
server (endpoint, chiave pubblica, codice di registrazione, DNS). Dal server:
`docker exec rdpm-sync dotnet rdpm-sync.dll export-client-config --url https://<tuo-dominio>:8443 > RdpManager.rdpmconfig`
(facoltativi: `--url-interno http://10.66.0.1:8787`, `--utente U --password P`, `--senza-chiave-al-server`). Dal PC di gestione,
senza entrare nel NAS: `pwsh scripts/new-client-config.ps1` (legge i valori da `config/locale.json` e via ssh). Il file contiene
il codice di registrazione: consegnalo in privato. Formato e uso nel README, sezione «File di configurazione unico».

Impostazioni facoltative in `.env`: `RDPM_VPN_ENDPOINT` (il deploy lo scrive dal dominio di `config/locale.json`), `RDPM_VPN_DNS`,
`RDPM_SYNC_OPEN_REGISTRATION=1` (registrazione libera, sconsigliata: chi si registra entra nella VPN).

Se il contenitore `wireguard` viene ricreato, `rdpm-sync` perde rete e socket: in `/volume1/docker/rdpm-sync` lancia
`docker-compose up -d --force-recreate` (all'avvio i peer si riapplicano da `wg0.conf` e dal database). Dopo il
riavvio del NAS ci pensa `S99rdpm-avvio.sh` (vedi sopra); se `/health` non risponde, guarda `/var/log/rdpm-avvio.log`.

Da salvare nelle copie di riserva (Hyper Backup): `./data/rdpm-sync.db` e `/volume1/docker/wireguard/config`
(chiavi del server e `wg0.conf`).

### Rete e sicurezza
- La porta 8787 è pubblicata **solo** su 127.0.0.1 del Synology: dall'esterno si entra solo dal proxy inverso HTTPS
  (8443). Mai aprire la 8787 sul router.
- Il traffico dei PC senza VPN è HTTPS: serve per il token e per potersi fidare della chiave del server WireGuard che
  si riceve. Dalla VPN vale anche `http://10.66.0.1:8787`.
- **Solo dalla VPN (dalla 1.6):** l'elenco dei PC (`GET /v1/vpn/overview`) e la plancia web (`/vpn…`) li vede
  solo chi arriva dal tunnel, cioè da un PC della VPN, da `10.66.0.2` a `10.66.0.254` (`10.66.0.1` è il server stesso).
  Conta l'indirizzo vero della connessione, mai `X-Forwarded-For`: chi passa da Caddy arriva da `127.0.0.1` o dalla rete
  di Docker ed è sempre «da fuori». Da fuori l'elenco è vuoto con `"vpnRequired": true` e la plancia risponde `403` con
  «La plancia si apre solo da un PC o da un telefono con la VPN accesa.». Login, registrazione, documento, i PC del
  proprio account (`/v1/vpn/devices`), file e relay restano uguali da fuori; `/health` da fuori dice solo se la
  separazione è applicata, senza il testo. Non serve nessuna impostazione: basta che rdpm-sync sia nella rete del
  contenitore `wireguard` (`network_mode: "container:wireguard"`), così vede gli indirizzi `10.66.0.N` dei PC. **Non
  impostare `ASPNETCORE_FORWARDEDHEADERS_ENABLED`:** con `true` ASP.NET prende l'indirizzo da `X-Forwarded-For`, che
  chiunque può scrivere, e una richiesta da Internet passerebbe per un PC della VPN. Il server lo scrive nel registro
  all'avvio.
- **Nomi per il file hosts (dalla 1.6):** `GET /v1/vpn/hosts`, senza token e solo dalla VPN, dà a un PC i nomi e gli
  indirizzi dei PC del suo account (lui compreso): marshmelloVPN li scrive nel file hosts invece di prenderli da un file
  che ogni utente del PC può cambiare. Il PC si riconosce dal suo indirizzo nel tunnel, che WireGuard lega alla sua
  chiave. Da fuori, e da `10.66.0.1`, `403`; un peer messo a mano riceve un elenco vuoto.
- **La plancia web è in HTTP**, protetta solo dal tunnel: la pagina di accesso dice di aprirla solo dall'app (pulsante
  «Amministrazione», che controlla la VPN prima di aprirla) e di scrivere la password solo con la VPN accesa. Non salvare
  `http://10.66.0.1:8787/vpn` nei preferiti: aperto con la VPN spenta, su un'altra rete, risponderebbe chiunque abbia
  quell'indirizzo.
- **Ogni account vede solo i suoi PC (dalla 1.6):** l'elenco per le app dà solo i PC dell'account del token, anche a
  un amministratore; nella plancia web chi non è amministratore vede solo i suoi. Gli amministratori
  (`RDPM_SYNC_WEB_ADMINS`) li vedono tutti nella plancia web, per gestirli.
- **Account separati anche nella rete (dalla 1.6):** i PC di account diversi non si raggiungono, e la rete di casa la
  raggiungono solo gli account col permesso «rete di casa» (colonna «Rete di casa» nella tabella degli account della
  plancia web, solo amministratori; gli account di prima della 1.6 lo hanno acceso, i nuovi spento). rdpm-sync resta
  senza capability: scrive le regole in `/var/run/wireguard/rdpm-isola.regole` e le applica il contenitore `wireguard`
  (servizio `svc-rdpm-isola`, vedi `server/wireguard-synology/LEGGIMI.md`, 6d). `/health` dice com'è andata nel campo
  `isolation`: `"text": "separazione applicata"` quando il contenitore ha applicato le ultime regole, «separazione non
  applicata: …» col motivo quando no. Il testo si vede solo dalla VPN o dal server stesso (loopback senza intestazioni
  di un proxy); da fuori solo `applied` e `current`. Finché la separazione non è applicata e aggiornata, rdpm-sync scrive
  un errore nel registro a ogni giro di manutenzione (ogni 5 minuti: «VPN: la separazione fra account non è a posto: …»)
  e la plancia web lo mostra in rosso agli amministratori. **Alla messa in opera della 1.6:** sul Synology ricostruisci
  l'immagine di `wireguard` (`docker-compose up -d --build` nella sua cartella), poi ricrea `rdpm-sync` e guarda
  `/health`; con podman vedi «Messa in opera della 1.6 con podman» qui sotto.
- **Le reti dei contenitori (dalla 1.6):** oltre alla rete di casa, rdpm-sync ferma per chi non ha il permesso anche
  le sottoreti IPv4 delle sue schede di rete, tranne `wg0` e `lo`. rdpm-sync sta nella rete del contenitore
  `wireguard`, quindi sono la rete dei contenitori (`eth0`, per esempio `172.18.0.0/16` con Docker o `10.88.0.0/16` con
  podman) con il suo gateway verso l'host: senza, un PC senza permesso, con l'«uscita da casa», arriverebbe ai servizi
  dell'host e agli altri contenitori. Si aggiungono sempre, anche con `RDPM_VPN_HOME_NET`; chi ha il permesso ci arriva.
- **Una rete che contiene la VPN** (per esempio una LAN `10.0.0.0/8`, che contiene `10.66.0.0/24`) non si può usare per
  la separazione: aprirebbe ai PC senza permesso i PC degli altri account. rdpm-sync la scarta, lo scrive nel registro
  («la rete 10.0.0.0/8 contiene la rete della VPN…») e in `/health`, e quella rete resta aperta a tutti. Scrivi in
  `RDPM_VPN_HOME_NET` le sottoreti vere, senza `10.66.0.0/24`.
- **Indirizzi liberati (dalla 1.6):** un indirizzo lasciato da un account (PC eliminato, tolto per inattività, cambio
  d'indirizzo) non va a un altro account per 2 minuti, il tempo che il contenitore applichi le regole nuove. Lo stesso
  account lo riprende subito.
- **Cosa resta scoperto, da sapere:**
  - le connessioni già aperte restano finché non si chiudono, anche dopo un cambio di permesso, un PC spostato di
    account o un indirizzo riassegnato: per tagliarle subito riavvia il contenitore `wireguard`;
  - i peer messi a mano in `wg0.conf`: passa tutto solo da e verso il primo indirizzo `/32` fra `10.66.0.2` e
    `10.66.0.254` dei loro `AllowedIPs`. Le altre reti (per esempio un router da sito a sito con
    `AllowedIPs = 10.66.0.50/32, 198.51.100.0/24`) e i peer con un indirizzo fuori da quell'intervallo si fermano verso
    la rete di casa e verso gli altri PC della VPN, come un PC di nessun account; Internet resta. Se ci sono peer così e
    devono funzionare come prima, per ora l'unica via è spegnere la separazione (`RDPM_VPN_ISOLATION=0`);
  - le regole fra i PC dello stesso account crescono col quadrato dei PC dell'account (20 PC, 380 regole): va bene
    finché i PC sono pochi, con molte decine di PC in un account il contenitore rallenta a ogni cambio;
  - il traffico dalla LAN verso la VPN non è filtrato: se il router di casa ha una route verso `10.66.0.0/24` attraverso
    il server, i dispositivi della LAN raggiungono i PC di tutti gli account. Senza quella route non arrivano;
  - tornare alla 1.5 e poi di nuovo alla 1.6: gli account creati mentre girava la 1.5 tornano senza il permesso «rete di
    casa» (la migrazione lo dà una volta sola, alla prima 1.6). Va riacceso a mano nella plancia web.
- Dopo 5 accessi sbagliati (stesso indirizzo e stesso utente) il login si blocca per 15 minuti; la registrazione
  dall'app è limitata a 10 tentativi ogni 15 minuti per indirizzo.
- Il log non contiene password, token né documenti (solo nome utente e indirizzo di eventi come accesso
  riuscito/fallito, account creato, PC aggiunto/tolto dalla VPN). Dei collegamenti via HTTPS scrive apertura e chiusura
  (indirizzo, durata, byte), mai il contenuto dei pacchetti.

## VPN automatica

Per un utente autenticato (Bearer; contratto completo in `docs/sync-server-api.md`):

| Chiamata | Effetto |
|---|---|
| `POST /v1/vpn/devices` `{name, publicKey, address?}` | primo IP libero in `10.66.0.0/24` (da `.2`; `.1` è il server); peer salvato nel database, scritto in `wg0.conf` e applicato con `wg set`; risponde col profilo: `address` (`10.66.0.N/32`), `serverPublicKey`, `endpoint`, `allowedIPs`, `dns`, `persistentKeepalive`. Stessa chiave = stesso peer (200, vale come contatto); stesso nome con chiave nuova = stesso indirizzo, chiave sostituita. `address` (facoltativo, dalla 1.4) è l'indirizzo che il PC aveva: per un PC nuovo si usa se è libero, altrimenti si prende il primo libero. Con `address` (riconferma o ritorno) il nome non sostituisce mai la chiave di un altro PC: se il nome è già preso si crea un PC nuovo col primo nome libero «<nome>-2», «<nome>-3»…, e la risposta lo porta. La chiave di un peer messo a mano in `wg0.conf` non si registra: 409 `key_in_use` |
| `GET /v1/vpn/devices` | i PC di **questo** account |
| `DELETE /v1/vpn/devices/{nome}` | toglie il PC dall'account e dal tunnel |

Un utente vede e toglie solo i propri PC (quelli degli altri sono «inesistenti»). Eliminare l'account toglie anche i
suoi peer. Limite di 20 PC per account (`RDPM_VPN_MAX_DEVICES`). Senza `RDPM_VPN_CONF` o senza `server.pub` le
chiamate rispondono `503 vpn_disabled`. Se `wg` non risponde, l'aggiunta fallisce con `503 vpn_unavailable` e non
lascia nulla nel database.

### PC inattivi e IP fisso (dalla 1.4)

La rete ha 253 indirizzi: i PC che non si vedono da tempo li liberano da soli.

- **Ultimo contatto** di un PC: il più recente fra l'ultima registrazione o riconferma (`POST /v1/vpn/devices`) e
  l'ultimo handshake WireGuard. Gli handshake si perdono quando il tunnel riparte, quindi il server li salva nel
  database: 1 minuto dopo l'avvio e poi ogni 5 minuti legge `wg show wg0 latest-handshakes`.
- **Partenza morbida**: al primo avvio della 1.4 su un database di prima (una volta sola) il conto di tutti i PC
  esistenti riparte da quel momento: nessuno viene tolto prima della soglia intera, e c'è il tempo di fissare l'IP di
  quelli importanti (per esempio un PC dell'ufficio spento da un mese).
- **Scadenza**: subito dopo, ogni PC **senza IP fisso** senza contatto da più di 30 giorni (`RDPM_SYNC_VPN_EXPIRY_DAYS`,
  o il valore della plancia, che vale di più; 0 = mai) viene tolto: niente più riga nel database, peer tolto da
  `wg0.conf` e dal tunnel, indirizzo di nuovo libero. Nel registro: `VPN: tolto <utente>/<nome> (<indirizzo>): nessun
  contatto dal <data>`. Se il server non riesce a leggere gli handshake (`wg` assente, errore o tempo scaduto) quel giro
  non toglie niente; se WireGuard non accetta la modifica i PC restano e si riprova al giro dopo.
- **IP fisso**: si accende dalla plancia; un PC con IP fisso non scade mai. I peer messi a mano in `wg0.conf`, fuori dal
  blocco gestito, non scadono mai e non si toccano.
- **Ritorno**: un PC tolto che si riaccende si registra di nuovo da solo (le app lo riconfermano ogni 15 minuti) e chiede
  il suo indirizzo di prima, che di solito è ancora libero.

Per vedere chi è stato tolto: `sudo /usr/local/bin/docker logs rdpm-sync | grep "VPN: tolto"`.

## VPN via HTTPS (collegamento di riserva, dalla 1.3)

Certe reti (per esempio il firewall di un'azienda) riconoscono WireGuard dal contenuto e lo bloccano dopo il primo
pacchetto: cambiare porta UDP non basta. L'HTTPS verso questo server invece passa. Quando WireGuard in UDP non riceve
risposta, marshmelloVPN (Windows dalla 2.4.0, Android dalla 1.1.0) e la VPN di RdpManager per Linux (dopo la 1.23.0)
mandano gli stessi pacchetti WireGuard dentro un WebSocket, da soli:

- indirizzo `wss://<tuo-dominio>:8443/v1/vpn/relay`, lo stesso della plancia. Caddy inoltra già tutto a rdpm-sync e
  gestisce da solo l'upgrade WebSocket: **non va toccato**, e sul router non si apre niente di nuovo;
- per ogni collegamento rdpm-sync apre un socket UDP verso `RDPM_VPN_RELAY_TARGET` (predefinito `127.0.0.1:51820`):
  condivide la rete del contenitore `wireguard`, quindi wireguard-go risponde lì. WireGuard vede il PC come
  `127.0.0.1:<porta>` e col roaming gli risponde;
- nessun accesso con account: WireGuard autentica e cifra ogni pacchetto con le chiavi dei due lati, e il relay raggiunge
  solo la porta di WireGuard, che scarta tutto ciò che non è suo. Chi apre il WebSocket senza le chiavi non ottiene più di
  chi manda pacchetti UDP alla 51820;
- limiti: 64 collegamenti aperti in tutto e 8 per indirizzo del cliente (oltre: `429 relay_busy`); un messaggio = un
  pacchetto da 1 a 2048 byte; un frame di controllo WebSocket ogni 20 s; chiusura dopo 120 s senza pacchetti in nessuna
  delle due direzioni (con il keepalive di 25 s di WireGuard non succede mentre il tunnel è vivo). Con la VPN automatica
  spenta risponde `503 vpn_disabled`;
- `curl https://<tuo-dominio>:8443/health` risponde con `"relay": true` se il server ha il collegamento via HTTPS.

Per vedere chi lo usa: `sudo /usr/local/bin/docker logs --tail 100 rdpm-sync | grep -E "VPN via HTTPS|Relay:"` (una riga
all'apertura e una alla chiusura, con indirizzo, durata, motivo, byte inviati a WireGuard, byte ricevuti da WireGuard,
rifiuti e byte verso il cliente). Protocollo completo in `docs/sync-server-api.md`.

**Se WireGuard non risponde** (dalla 1.5): quando su `RDPM_VPN_RELAY_TARGET` non ascolta nessuno, per esempio perché
rdpm-sync non sta nella rete del contenitore `wireguard`, il sistema risponde a ogni pacchetto con un ICMP «porta chiusa».
rdpm-sync lo scrive nel registro:
- all'avvio, con la VPN automatica accesa: manda un byte alla porta (WireGuard lo scarta) e, se arriva il rifiuto,
  «Relay: all'avvio WireGuard non risponde su 127.0.0.1:51820 (porta chiusa): controlla RDPM_VPN_RELAY_TARGET e che
  rdpm-sync stia nella rete del contenitore di WireGuard». Altrimenti una riga dice che la porta non risulta chiusa;
- in ogni collegamento, al primo rifiuto, la stessa frase con «(collegamento di <indirizzo>)». Una volta per
  collegamento, non per pacchetto;
- nella riga di chiusura, per esempio «4440 byte inviati a WireGuard, 0 byte ricevuti da WireGuard, 30 rifiutati (porta
  chiusa)». I byte «inviati» sono quelli che il sistema ha accettato: se non ne torna nessuno e ci sono rifiuti, i
  pacchetti non sono arrivati a WireGuard.

Il contenitore va creato con la rete di `wireguard` (`network_mode: "container:wireguard"` nel compose, o
`--network container:wireguard` con `docker run` e `podman run`).

## Messa in opera della 1.6 con podman

Per un server con i contenitori creati a mano con podman, senza compose. I nomi `wireguard` e `rdpm-sync` sono quelli
di questo LEGGIMI: se i tuoi contenitori si chiamano diversamente, cambiali nei comandi. Senza questi passi rdpm-sync
1.6 scrive le regole ma nessuno le applica, e gli account si vedono fra loro come prima.

1. **`wg0.conf` di prima.** Se le righe `PostUp`/`PostDown` hanno `iptables-legacy` senza `-w 5`, aggiungilo (le righe
   che l'hanno già restano come sono):

       sed -i '/^Post/ s/iptables-legacy -\([^w]\)/iptables-legacy -w 5 -\1/g' <cartella della configurazione>/wg0.conf

   Senza, un `PostUp` che trova occupato il lock di iptables (lo prende anche il servizio della separazione) fallisce e
   `wg-quick` toglie il tunnel.
2. **Immagine di `wireguard`.** Dalla copia del repository:
   `podman build -t rdpm-wireguard server/wireguard-synology`. L'immagine ha in più il servizio `svc-rdpm-isola`, che
   applica le regole e parte dopo `svc-wireguard`, il servizio s6 dell'immagine di base che accende i tunnel: se quella
   non l'ha, la build si ferma. Ricrea il contenitore `wireguard` da questa immagine con le stesse opzioni di prima (rete,
   porte, `NET_ADMIN`, la cartella della configurazione in `/config`).
3. **Cartella `run` condivisa.** La stessa cartella dell'host va montata in tutti e due i contenitori su
   `/var/run/wireguard`: lì c'è il socket di wireguard-go e lì rdpm-sync scrive `rdpm-isola.regole` e il contenitore
   `wireguard` risponde in `rdpm-isola.applicato`. Per esempio `-v <cartella>/run:/var/run/wireguard` in
   `podman run` di tutti e due. Con due cartelle diverse le regole non arrivano mai.
4. **`rdpm-sync`.** Ricrealo dopo `wireguard`, con `--network container:wireguard`, la cartella `run` del punto 3 e
   l'immagine 1.6.
5. **Controllo delle regole**, dentro `wireguard`:
   - `podman exec wireguard iptables-legacy -w 5 -S RDPM-ISOLA` elenca la catena: la prima riga è
     `-N RDPM-ISOLA`, poi le regole (`-A RDPM-ISOLA …`), verso la fine i DROP delle reti, per ultima `-o wg0 -j DROP`;
   - `podman exec wireguard iptables-legacy -w 5 -S FORWARD | sed -n 2p` deve dare
     `-A FORWARD -i wg0 -j RDPM-ISOLA`, cioè il salto in cima a FORWARD.
6. **Condizione di fine deploy: `/health`.** Dal server stesso, nella rete dei contenitori (`rdpm-sync` non ha `curl`,
   `wireguard` sì):
   `podman exec wireguard curl -fsS http://127.0.0.1:8787/health`. Il deploy è finito solo se `isolation` ha
   `"applied":true`, `"current":true` e `"text":"separazione applicata"`. Ogni altro testo dice cosa manca: «rete di casa
   sconosciuta» (imposta `RDPM_VPN_HOME_NET`), «contiene la rete della VPN» (scrivi le sottoreti vere), «non applicata»
   col motivo (guarda il registro di `wireguard`: `podman logs wireguard`; «righe non ammesse nel file delle regole»
   vuol dire che il file non viene da questo rdpm-sync).
7. **Il registro di `rdpm-sync`** non deve avere, dopo 5 minuti, righe «VPN: la separazione fra account non è a posto».

**Da verificare sul server (non cambiato in questa versione):** rdpm-sync si fida di `X-Forwarded-For` solo dal
loopback e da `172.16.0.0/12` (la rete di Docker), per sapere l'indirizzo vero dei client nei limiti dei tentativi
di accesso. Con podman la rete dei contenitori di solito è `10.88.0.0/16`, fuori da quell'intervallo: se Caddy arriva a
rdpm-sync da lì, tutti i client hanno l'indirizzo di Caddy, e dopo 30 accessi sbagliati in 15 minuti, di chiunque,
l'accesso si blocca per tutti. Guarda nel registro di `rdpm-sync` da che indirizzo arrivano gli accessi.

## Creare un account

Dall'app: **Registrati** (se la registrazione è attiva, vedi `.env`). Oppure con il comando (la password si digita nel
terminale, non resta in nessun file):

```
sudo /usr/local/bin/docker exec -it rdpm-sync dotnet rdpm-sync.dll crea-account giovanni
```

Altri comandi: `lista-account`, `elimina-account <utente>` (toglie anche documento e token; i suoi PC spariscono dal
tunnel al prossimo riavvio del server, oppure elimina l'account via HTTP con la chiave di amministrazione, che li toglie
subito).

In alternativa, con la chiave di amministrazione via HTTP (serve il segreto derivato dalla password, cioè lo fa il
cliente: vedi il contratto, `POST /v1/admin/accounts`).

In RdpManager l'indirizzo del server va scritto (nessun valore predefinito); con la VPN accesa vale anche
`http://10.66.0.1:8787`. Più PC con lo stesso utente e la stessa password vedono gli stessi dati.

## Impostazioni (variabili d'ambiente)

| Variabile | Predefinito | Significato |
|---|---|---|
| `RDPM_SYNC_ADMIN_KEY` | vuota | chiave per `/v1/admin/*` (≥16 caratteri); vuota = amministrazione HTTP spenta |
| `RDPM_SYNC_DB` | `rdpm-sync.db` (nel container `/data/rdpm-sync.db`) | file del database |
| `RDPM_SYNC_LISTEN` | `127.0.0.1` (nel container `0.0.0.0`) | indirizzo di ascolto |
| `RDPM_SYNC_PORT` | `8787` | porta |
| `RDPM_SYNC_TOKEN_DAYS` | `30` | durata del login |
| `RDPM_SYNC_MAX_DOC_MB` | `8` | dimensione massima del documento |
| `RDPM_SYNC_OPEN_REGISTRATION` | vuota | `1` = chiunque raggiunga il server può registrarsi (`POST /v1/register`) |
| `RDPM_SYNC_REGISTRATION_CODE` | vuota | se impostato, la registrazione richiede questo codice (attiva anche senza `OPEN_REGISTRATION`) |
| `RDPM_VPN_CONF` | vuota (nel container `/vpn/wg0.conf`) | percorso di `wg0.conf`; vuota = VPN automatica spenta |
| `RDPM_VPN_SERVER_PUBLIC_KEY` | letta da `server.pub` accanto a `wg0.conf` | chiave pubblica del server WireGuard |
| `RDPM_VPN_ENDPOINT` | vuota (nessun default) | endpoint scritto nei profili |
| `RDPM_VPN_DNS` | vuota | DNS scritto nei profili |
| `RDPM_VPN_LAN_ENDPOINT` | vuota | endpoint del server dentro la LAN (es. `192.168.1.10:51820`), scritto nei profili: i PC in LAN lo usano al posto di quello pubblico (niente hairpin NAT). `docker-compose.yml` lo passa al contenitore; vuota = nessun endpoint LAN. Dalla 1.3.1 il server lo dà anche con l'elenco dei PC (`GET /v1/vpn/overview`, campo `lanEndpoint`): se il server cambia macchina basta cambiare questa variabile e ricreare il contenitore, e i PC già registrati lo seguono da soli (marshmelloVPN 2.4.1 e RdpManager per Linux più nuovo della 1.23.0); i client più vecchi tengono l'indirizzo ricevuto alla registrazione |
| `RDPM_VPN_RELAY_TARGET` | `127.0.0.1:51820` | dove il collegamento via HTTPS (`/v1/vpn/relay`) consegna i pacchetti WireGuard, come IP:porta (un valore non valido lascia il predefinito, con un avviso nel log). `docker-compose.yml` lo passa al contenitore |
| `RDPM_VPN_INTERFACE`, `RDPM_VPN_WG` | `wg0`, `wg` | interfaccia e comando `wg` |
| `RDPM_VPN_RUN_DIR` | `/var/run/wireguard` se c'è `RDPM_VPN_CONF` | cartella condivisa col contenitore `wireguard` dove si scrivono le regole della separazione fra account (`rdpm-isola.regole`) e si legge se sono applicate (`rdpm-isola.applicato`) |
| `RDPM_VPN_HOME_NET` | vuota | reti di casa (es. `192.0.2.0/24`, più reti separate da virgola) che raggiungono solo gli account col permesso «rete di casa»; vuota = quelle del NAT verso la LAN nelle righe `PostUp` di `wg0.conf`. `docker-compose.yml` la passa al contenitore |
| `RDPM_VPN_ISOLATION` | accesa | `0` = separazione fra account spenta: la catena resta vuota e tutti i PC si vedono come prima della 1.6. `docker-compose.yml` la passa al contenitore |
| `RDPM_VPN_MAX_DEVICES` | `20` | PC per account |
| `RDPM_SYNC_VPN_EXPIRY_DAYS` | `30` | giorni senza contatto dopo cui un PC senza IP fisso si toglie dalla VPN (da 0 a 3650; 0 = mai). Il valore salvato dalla plancia vale di più. `docker-compose.yml` lo passa al contenitore |
| `RDPM_SYNC_WEB_ADMINS` | vuoto | utenti (separati da virgola) che nella plancia web `/vpn` sono amministratori: modificano ed eliminano ogni PC, ne cambiano l'account, impostano i giorni della scadenza e reimpostano le password. `docker-compose.yml` la passa al contenitore: scrivila nel `.env` (es. `RDPM_SYNC_WEB_ADMINS=utente@example.com`); vuota = nella plancia nessuno è amministratore. Metti solo account che esistono già: con la registrazione aperta un nome libero potrebbe prenderlo chiunque |
| `RDPM_SYNC_FILE_DAYS` | `7` | giorni dopo cui un file non ritirato, o un caricamento a pezzi non toccato, viene cancellato |
| `RDPM_SYNC_MAX_PENDING_FILES` | `50` | file in attesa al massimo per account, compresi i caricamenti non finiti |
| `RDPM_SYNC_FILES_DIR` | `transfers` accanto al database | cartella dei file in transito |

`RDPM_SYNC_MAX_FILE_MB` non esiste più dalla 1.4: se è impostata il server la ignora e lo scrive nel registro all'avvio.

Plancia web di marshmelloVPN: `http://10.66.0.1:8787/vpn`, **solo con la VPN accesa** (dalla 1.6; da fuori, anche
da `https://<server>/vpn`, risponde `403` con «La plancia si apre solo da un PC o da un telefono con la VPN accesa.»).
Accesso con gli account esistenti, senza accesso rimanda a `/vpn/accesso`. Mostra dispositivi, IP VPN, connesso sì/no
(ultimo handshake da `wg show`, altrimenti ultimo contatto salvato) e dati del server; mai chiavi. Dalla 1.6 chi non è
amministratore vede solo i PC del suo account; gli amministratori tutti, compresi i peer messi a mano. La password viaggia
nel modulo dentro il tunnel, che è cifrato; il cookie è HttpOnly (e Secure quando la pagina arriva in HTTPS).

Dalla 1.4 ogni scheda di un PC mostra anche l'etichetta «IP fisso» e, se il PC può scadere, «Si toglie dalla rete il
<data> se non si collega prima». Chi può fare cosa:

- **chiunque**, sui PC del proprio account: **Modifica** (nome, indirizzo `10.66.0.N` con N da 2 a 254, casella «IP fisso:
  non togliere mai questo PC») ed **Elimina**. Il nome segue le regole della registrazione e dev'essere libero
  nell'account (i file in attesa seguono il nome); l'indirizzo dev'essere libero fra i PC gestiti e fra i peer messi a
  mano. Dopo il salvataggio il server riscrive `wg0.conf` e applica al tunnel; un indirizzo nuovo arriva al PC alla
  prossima riconferma (entro 15 minuti) o al riavvio della VPN. Un PC eliminato ma ancora acceso e collegato
  all'account si registra di nuovo da solo;
- **amministratori** (`RDPM_SYNC_WEB_ADMINS`): ogni PC, e in più l'**account proprietario** di un PC (il nome dev'essere
  libero nell'account di arrivo; i file in attesa restano nell'account di prima), l'impostazione «Togli i PC senza
  contatto da N giorni (0 = mai)» (vuota = torna a `RDPM_SYNC_VPN_EXPIRY_DAYS`) e «Reimposta password».

Ogni errore (nome non valido o già usato, indirizzo occupato o fuori rete, account inesistente, PC non trovato, WireGuard
che non risponde) torna alla plancia con un messaggio; se WireGuard non risponde il database torna com'era. Chi non è
amministratore non scopre niente dei PC degli altri account: un PC di un altro account è «PC non trovato.» come uno che
non c'è, e un indirizzo occupato (o liberato da poco da un altro account) è solo «Indirizzo non disponibile». I peer messi
a mano in `wg0.conf` restano in sola lettura. Rotte (tutte POST con il token anti-falsificazione `csrf` della pagina):
`/vpn/pc/modifica` (`id`, `nome`, `indirizzo`, `ipfisso`, `account`), `/vpn/pc/elimina` (`id`; la vecchia `/vpn/revoca`
fa lo stesso), `/vpn/impostazioni` (`giorni`).

**Dalle app (dalla 1.5).** Il pulsante «Amministrazione» nella plancia delle app apre questa pagina nel browser con
l'accesso già fatto, con lo stesso account dell'app: l'app chiede `POST /v1/web/link` con il suo token e apre
`http://10.66.0.1:8787/vpn/entra?c=<codice>` (fino alla 1.5 era `https://<server>/vpn/entra?c=<codice>`; dalla 1.6 la
plancia si apre solo dalla VPN, e con la VPN spenta il pulsante delle app è spento con «Si apre solo con la VPN accesa»:
l'app guarda in quel momento se la scheda della VPN del PC ha un indirizzo `10.66.0.N`, e senza non chiede nemmeno il
codice; lo stesso indirizzo su un'altra scheda non conta).
Il codice vale 60 secondi e una volta sola; il server lo tiene solo in memoria e
solo come SHA-256 (un riavvio lo annulla), al massimo 5 per account (il sesto butta il più vecchio). Uno sbagliato,
scaduto o già usato porta alla pagina di accesso (400) e conta nei tentativi per indirizzo, come una password sbagliata.
La sessione è la stessa di un accesso con la password: cosa si può fare lo decide `RDPM_SYNC_WEB_ADMINS`, come sempre.
Nel registro c'è una riga «Plancia web aperta dall'app» con utente e PC, mai il codice. I dettagli sono in
`docs/sync-server-api.md`.

## File fra i PC (a pezzi dalla 1.4)

Scambio di file fra i PC dello stesso account: stesso token della plancia, intestazione `X-Device-Name` = il PC che
chiama. Il file passa dal server: chi invia carica, chi riceve scarica, anche se il destinatario è spento.

**Nessun limite di grandezza.** Conta solo lo spazio sul disco: un file si accetta se ci sta lasciando 1 GB libero,
contando anche i byte che i caricamenti non finiti devono ancora scrivere. Se non ci sta: `507 server_full`, con
«Sul server ci sono 12,3 GB liberi: il file ne occupa 20,0 GB.». La rotta vecchia ricontrolla lo spazio anche durante
l'invio (un corpo senza `Content-Length` non dice quanto è grande).

**Rotte vecchie** (le app di prima, tutto in una richiesta; restano): `POST /v1/vpn/files?to=<PC>&name=<file>` (corpo =
contenuto, risponde 201 con `{id, from, to, name, size, createdUtc}`), `GET /v1/vpn/files` (i file pronti per il PC che
chiama), `POST /v1/vpn/files/{id}/accept` (scarica e cancella), `POST /v1/vpn/files/{id}/reject` (cancella).

**Caricamento a pezzi** (pausa, ripresa, pezzi in parallelo). Un caricamento appartiene al PC che l'ha cominciato: gli
altri PC, anche dello stesso account, ricevono 404. Finché non è completo il destinatario non lo vede.

| Chiamata | Effetto |
|---|---|
| `POST /v1/vpn/files/uploads` `{to, name, size}` | controlla destinatario, nome, file in attesa e spazio; crea il caricamento e risponde 201 `{id, partSize, parts}` (pezzi da 8 MiB, l'ultimo più corto; `size` 0 = file vuoto, 0 pezzi) |
| `PUT /v1/vpn/files/uploads/{id}/parts/{n}` | corpo = i byte del pezzo `n` (da `n × partSize`), intestazione `X-Part-Sha256` con lo SHA-256 in esadecimale; 204. Ripetere un pezzo lo sovrascrive; pezzi diversi si scrivono insieme, ognuno al suo posto |
| `GET /v1/vpn/files/uploads/{id}` | per riprendere: `{id, to, name, size, partSize, parts, state, createdUtc, received: [0,1,2,5,…]}`; `state` è `uploading` o `ready` (pronto: `received` li elenca tutti) |
| `GET /v1/vpn/files/uploads` | `{uploads: [...]}`: i caricamenti non finiti di questo PC, come sopra |
| `POST /v1/vpn/files/uploads/{id}/complete` | con tutti i pezzi: calcola lo SHA-256 del file, lo rende pronto e risponde 201 come la rotta vecchia (ripetuto: stessa risposta); se ne mancano: `409 parts_missing` con `missing: [...]` |
| `DELETE /v1/vpn/files/uploads/{id}` | chi invia annulla: file parziale e riga cancellati, 204 |
| `GET /v1/vpn/files/{id}/content` | chi riceve scarica un file pronto, anche a pezzi con `Range: bytes=a-b` (206 e `Content-Range`; fuori dal file 416). Intestazioni `X-File-Name` (codificato come in un URL) e `X-File-Sha256`. Non cancella |
| `POST /v1/vpn/files/{id}/done` | chi riceve conferma di avere tutto: file e riga cancellati, 204 |

Errori dei pezzi: `400 invalid_part` (numero fuori dal file), `400 part_sha_missing` (manca l'impronta o non è
esadecimale da 64 caratteri), `400 part_size` (lunghezza sbagliata), `422 part_corrupt` (l'impronta non corrisponde: il
pezzo non conta, e se ce n'era uno buono al suo posto resta quello), `404 upload_not_found` (caricamento scaduto,
annullato o di un altro PC: si ricomincia da capo), `409 upload_closed` (il caricamento è già completo; anche per
`DELETE` di un file già pronto, che ormai può solo rifiutare il destinatario).

Altre regole:
- sul disco, nella cartella dei file: `<id>.part` mentre si carica, `<id>.bin` quando è pronto; i pezzi arrivati sono
  nel database (tabella `transfer_parts`) e sopravvivono a un riavvio del server. Su Linux il file parziale è sparso:
  i pezzi non ancora arrivati non occupano il disco;
- un pezzo che arriva dopo `complete` o dopo l'annullamento non tocca niente (`409` o `404`): chi chiude aspetta i
  pezzi già in scrittura e intanto non ne fa cominciare altri;
- `complete` legge tutto il file per l'impronta: con un file grande ci vogliono minuti (alla velocità del disco). Le app
  devono dargli un tempo lungo; se lo interrompono e lo richiamano, il server finisce il primo, il secondo lo aspetta e
  riceve la stessa risposta 201;
- un caricamento non toccato da `RDPM_SYNC_FILE_DAYS` giorni si cancella; un file pronto si conserva per altrettanti
  giorni da quando è diventato pronto;
- i limiti di Kestrel sul corpo: nessuno per la rotta vecchia, `partSize` più 4 KB per un pezzo; per tutto il resto il
  documento in base64 più un margine (`RDPM_SYNC_MAX_DOC_MB` resta);
- l'impronta `X-File-Sha256` c'è per ogni file arrivato dalla 1.4, anche con la rotta vecchia; i file già in attesa
  prima dell'aggiornamento non l'hanno;
- nel registro una riga quando un caricamento comincia e una quando finisce, viene annullato o scade; mai una per pezzo.

## Senza Docker (prove)

```
dotnet run --project server/rdpm-sync
$env:RDPM_SYNC_ADMIN_KEY = "una-frase-casuale-lunga"   # PowerShell
dotnet run --project server/rdpm-sync -- crea-account prova
```

## Configurazione locale

Dominio, alias SSH del NAS e rete locale stanno in `config/locale.json` (radice del progetto), che non si pubblica: copia
`config/locale.example.json` e compilalo. `deploy-synology.ps1` lo legge e passa i valori allo script sul NAS; il `.env`
sul NAS (da `.env.example`) è escluso dal repository. Nel codice non c'è nessun indirizzo predefinito.
