# marshmelloVPN: collegamento di riserva via HTTPS

Data: 2026-12-09. Riguarda il server rdpm-sync (questo repository), marshmelloVPN per Windows
(`C:\Users\utente\Documents\marshmelloVPN`), marshmelloVPN per Android (`C:\Users\utente\Documents\marshmelloVPN-android`) e
la VPN di RdpManager per Linux (questo repository, sezione «Linux»).

## Perché

Da una rete aziendale un PC non si collega: il firewall blocca WireGuard. Anche Tailscale va acceso prima da un telefono esterno.
Misure fatte sul NAS il 09/12/2026 con tcpdump:

- dall'indirizzo pubblico dell'azienda arrivano senza problemi le connessioni HTTPS a `server.example.com:8443` (la plancia);
- verso UDP 51820 arriva **un solo** pacchetto, poi più niente; il server risponde con un handshake ogni 5 s, ma non torna
  indietro nulla;
- dalla stessa rete Tailscale ha un collegamento UDP diretto.

Il firewall quindi non chiude una porta: riconosce WireGuard dal contenuto (DPI) e lo blocca dopo il primo pacchetto.
Cambiare porta UDP non basta. Quello che passa sicuramente è HTTPS verso il server di sincronizzazione.

**Obiettivo:** quando WireGuard in UDP non riceve risposta, il client manda gli stessi pacchetti WireGuard dentro una
connessione WebSocket su HTTPS, verso lo stesso indirizzo della plancia. Il server li consegna a WireGuard. Tutto da solo,
senza che l'utente debba fare niente.

**Non obiettivi:**
- cambiare il protocollo WireGuard o le chiavi;
- nascondersi da un'ispezione TLS che blocca il dominio;
- un proxy HTTP con autenticazione.

## Protocollo «relay» versione 1

- **Indirizzo:** `wss://<host>:<porta>/v1/vpn/relay`, lo stesso host e la stessa porta pubblica del server di
  sincronizzazione (oggi `wss://server.example.com:8443/v1/vpn/relay`).
  - Caddy (porta 8443) inoltra già tutto a rdpm-sync su `127.0.0.1:8787` e gestisce da solo l'upgrade WebSocket: Caddy
    non va toccato.
- **Trasporto:** WebSocket RFC 6455 su HTTP/1.1.
  - Il client chiede il sottoprotocollo `marshmellovpn-relay.1` (`Sec-WebSocket-Protocol`) e il server lo conferma.
  - Una richiesta che non lo chiede riceve HTTP 400 `{"error":"relay_protocol"}`.
  - Una richiesta che non è WebSocket riceve 400 `{"error":"websocket_required"}`.
- **Messaggi:** un messaggio binario = un datagramma UDP di WireGuard, da 1 a 2048 byte.
  - Il server chiude con 1009 un messaggio più grande e con 1003 un messaggio di testo.
  - Il client ignora i messaggi di testo.
- **Lato server:**
  - per ogni connessione WebSocket il server apre un socket UDP collegato alla destinazione `RDPM_VPN_RELAY_TARGET`
    (predefinita `127.0.0.1:51820`). rdpm-sync condivide la rete del contenitore wireguard, quindi wireguard-go risponde
    lì;
  - inoltra ogni messaggio come datagramma e ogni datagramma ricevuto come messaggio binario;
  - WireGuard vede il PC come `127.0.0.1:<porta>` e ci risponde: il roaming di WireGuard fa il resto.
- **Tempi:**
  - il server manda un ping WebSocket ogni 20 s;
  - chiude la connessione dopo 120 s senza datagrammi in nessuna delle due direzioni. Con il keepalive di 25 s di
    WireGuard non succede mai mentre il tunnel è vivo.
- **Limiti:**
  - al massimo 64 connessioni relay aperte in tutto e 8 per indirizzo del cliente;
  - l'indirizzo del cliente è quello di `SyncApp.ClientIp`, cioè X-Forwarded-For solo se la connessione viene da
    loopback;
  - oltre i limiti il server risponde 429 `{"error":"relay_busy"}`.
- **VPN spenta sul server** (`Enabled` falso): 503 `{"error":"vpn_disabled"}`, come le altre rotte della VPN.
- **Nessun accesso con account:**
  - WireGuard autentica e cifra ogni pacchetto con le chiavi dei due lati;
  - il relay raggiunge solo la porta locale di WireGuard, che scarta tutto ciò che non è suo;
  - chi apre un WebSocket senza le chiavi non ottiene niente più di chi manda pacchetti UDP alla porta 51820.
- **Registro:** una riga all'apertura e una alla chiusura, con indirizzo del cliente, durata e byte nei due sensi. Mai il
  contenuto dei pacchetti.
- **`/health`:** aggiunge `"relay": true`. Serve per le prove e per vedere a colpo d'occhio che il server lo supporta.

## Lato client: regole comuni a Windows e Android

**Indirizzo del relay**, nel primo di questi casi che si applica:
1. la chiave `Relay = wss://…` nella sezione `[Peer]` del profilo (come già `LanEndpoint`);
2. se si conosce l'indirizzo `https://` del server dell'account: `wss://<host>:<porta>/v1/vpn/relay` con lo stesso host e
   la stessa porta. Il percorso è sostituito, non aggiunto;
3. altrimenti, dal nome dell'endpoint pubblico (`Endpoint = host:porta`): `wss://<host>:8443/v1/vpn/relay`. 8443 è la
   porta fissa del server (Caddyfile).

Il servizio Windows conosce solo `vpn.conf`, quindi per i profili già installati vale la regola 3. Per i profili nuovi
l'app scrive `Relay` usando la regola 2.

**Certificato TLS:**
- non si controlla. Dentro passa solo WireGuard, già cifrato e autenticato con la chiave pubblica del server: chi si mette
  in mezzo può solo bloccare, come può fare comunque;
- così il relay passa anche dai firewall che ispezionano il TLS con un loro certificato;
- il nome del server va comunque nel TLS (SNI) e nell'Host;
- si usa il proxy di sistema, se c'è.

**Ponte locale:**
- un socket UDP su `127.0.0.1` a porta libera; l'endpoint del peer WireGuard diventa `127.0.0.1:<porta>`;
- i datagrammi che WireGuard manda al ponte diventano messaggi; i messaggi diventano datagrammi verso l'indirizzo da cui
  WireGuard ha scritto l'ultima volta;
- se il WebSocket cade mentre il relay è in uso, si riapre dopo 1, 2, 5 e poi 15 s al massimo. Intanto i datagrammi si
  scartano: WireGuard ritrasmette da solo.

**Ordine dei tentativi:**
- ogni tentativo senza handshake dura `SwitchTimeout` (20 s) in UDP e 30 s col relay;
- PC **fuori** dalla rete del server: endpoint pubblico UDP → relay → endpoint LAN UDP (se il profilo ce l'ha) → di nuovo
  dall'inizio;
- PC **dentro** la rete del server: endpoint LAN UDP → endpoint pubblico UDP → relay → di nuovo dall'inizio;
- senza relay (server vecchio, vedi sotto) l'ordine resta quello di oggi.

**Quando un tentativo funziona:**
- il primo handshake rende «conosciuto» quel modo. Si resta lì finché la rete non cambia o il tunnel non risponde più
  (5 minuti senza handshake): allora si sceglie di nuovo dall'inizio;
- se cambiano gli indirizzi IPv4 locali e restano diversi per almeno 6 s (`NetworkChangeDelay`), si ricomincia dal
  primo modo in qualunque modo si sia, anche se è lo stesso UDP già in uso. Costa un paio di secondi di VPN spenta, ma
  serve: senza riaccendere nessun handshake nuovo parte prima del rinnovo, e una rete che blocca WireGuard (per esempio
  arrivando in azienda dal 5G) si scoprirebbe solo dopo i 5 minuti. Col relay in uso, poi, sulle reti che lasciano
  passare l'UDP è più veloce tornarci.

- il relay può diventare «conosciuto» per caso: per esempio il server torna proprio durante il tentativo relay. Quindi,
  senza «sempre via HTTPS», 15 minuti dopo che il relay è diventato conosciuto si fa **una sola** riprova dall'UDP. Se
  fallisce si torna al relay e non si riprova più fino al prossimo cambio di rete. Windows dalla 2.4.0; Android lo
  avrà in una versione successiva, ma il telefono cambia rete spesso e ricomincia comunque;
- un giro completo dei modi senza nessun handshake (server spento o Internet assente) aspetta 2 minuti prima del giro
  successivo, così l'adattatore non si ricrea di continuo e il registro non si riempie.

**Cosa conta come cambio di rete su Windows:**
- la rete nuova non ha nessun indirizzo IPv4 e nessun gateway in comune con quella dell'accensione, oppure il PC è
  passato dentro o fuori la rete del server;
- una scheda in più o in meno (cavo e Wi-Fi insieme, dock, hotspot USB) non conta: WireGuard cambia strada da solo;
- tra due riaccensioni per cambio di rete passano almeno 60 s.

**Uscita da casa:** i 45 s senza handshake che la sospendono si contano dalla sua accensione, non dall'inizio di ogni
tentativo. Altrimenti il giro dei modi la terrebbe accesa per sempre, e il PC resterebbe senza Internet.

**Server senza relay** (risposta HTTP 404, oppure 400 o 426 all'upgrade):
- il relay non si prova più finché gli indirizzi IPv4 locali non cambiano, e comunque per al massimo 2 minuti. Con
  «sempre via HTTPS» e WireGuard in UDP che risponde (il tunnel senza relay ha avuto un handshake) resta 1 ora, e un
  tunnel in UDP che funziona non si interrompe. Quelle risposte possono venire anche da un proxy aziendale, o dal server
  che si riavvia: un'ora per tutti teneva giù la VPN dove l'UDP è bloccato (dicembre 2026);
- passato il tempo, se il tunnel in UDP non risponde, il relay si riprova subito, senza aspettare la fine della pausa:
  «Riprovo anche il collegamento via HTTPS (sono passati 2 minuti).»;
- una riga nel registro, una volta sola finché il relay non va o la rete non cambia: «Il server non ha risposto al
  collegamento via HTTPS (HTTP <codice>): se il server non è aggiornato va aggiornato.»

Gli errori di rete o TLS sono un tentativo fallito come gli altri.

**Tutto il traffico nel tunnel** («Uscita da casa» su Windows, profilo 0.0.0.0/0 su Android):
- col relay in uso, l'IPv4 del server del relay (risolto all'accensione) esce dalle rotte del tunnel come /32: le rotte
  diventano il complemento di quell'indirizzo;
- altrimenti la connessione del relay entrerebbe nel tunnel stesso;
- su Windows cambiano solo le rotte aggiunte dal runner. Su Android cambia `AllowedIPs` del peer, perché GoBackend ne
  ricava le rotte.

**Impostazione per l'utente:** «Collegamento: automatico (predefinito) / sempre via HTTPS».
- «sempre via HTTPS» salta l'UDP e usa subito il relay;
- serve sulle reti che bloccano WireGuard dopo qualche minuto invece che subito, e per le prove.

**Stato visibile:**
- il registro scrive il modo in uso, per esempio «Tunnel acceso (via HTTPS: la rete blocca WireGuard)»;
- lo stato mostrato all'utente aggiunge «via HTTPS» quando il relay è in uso.

## Linux (VPN di RdpManager)

Su Linux non c'è il servizio di marshmelloVPN: il tunnel lo porta su l'app RdpManager, con NetworkManager (`nmcli`, senza
password) oppure con `wg-quick` tramite `pkexec`, che chiede la password di amministratore a ogni comando. Valgono le regole
comuni (indirizzo 1-2-3, TLS non controllato con SNI e Host, ponte, 20/30 s, server senza relay, registro), con queste
differenze.

**Codice:**
- indirizzo, ponte e percorso sono in `RdpManager.Core` (`VpnRelay`, `VpnRelayBridge`, `VpnRelayRoute`), presi da
  MarshmelloVpn.Core senza API di Windows;
- proxy: quello predefinito di .NET, che su Linux legge `https_proxy`, `http_proxy` e `no_proxy`;
- comandi in `LinuxWireGuard`, supervisione in `LinuxVpnAutoConnector`, rete locale in `LinuxLocalNetwork`.

**Ponte nel processo dell'app:**
- in UDP il tunnel resta quello di prima, con l'endpoint vero: niente cambia per chi non è bloccato;
- prima di toccare il tunnel (accensione, passaggio, cambio dal pannello) il ponte si avvia e si aspetta al massimo 5 s
  (`LinuxWireGuard.BridgeOpenTimeout`) che il WebSocket sia aperto, senza risposta «senza relay». Se non lo è il ponte si
  scarta e il tunnel non si tocca: niente reimportazione e niente `pkexec`. Il relay conta come provato a vuoto per quel
  giro; un 404, 400 o 426 scrive la riga del server senza relay e vale 2 minuti (o un'ora), come sopra. Con «sempre via HTTPS»
  l'accensione usa allora l'UDP, e un tunnel già acceso in UDP resta com'è;
- col relay il tunnel si riaccende col `.conf` che ha `Endpoint = 127.0.0.1:<porta del ponte>`. NetworkManager lo reimporta
  senza chiedere niente. Con `wg-quick` il tunnel non si spegne: cambia solo l'endpoint del peer con
  `pkexec wg set <tunnel> peer <chiave pubblica> endpoint <endpoint>`, una sola richiesta della password invece delle due di
  down e up. Il registro e il testo della finestra dicono che con wg-quick quel passaggio chiede la password;
- se l'app si chiude sul relay il tunnel resta su e il ponte muore. Al prossimo avvio la regola «acceso ma non risponde» lo
  sistema da sola.

**Profilo:**
- `Relay` sta in `vpn.json` (`VpnProfile.Relay`). Lo scrive la regola 2 a ogni registrazione del PC
  (`VpnProvisioning.Apply` con l'indirizzo del server dell'account): se l'indirizzo non è https resta vuoto e vale la regola 3;
  le chiamate senza indirizzo (rotazione e nuova registrazione della chiave) non lo toccano. Importare il file di un altro
  server lo svuota;
- il `.conf` per wg-quick e NetworkManager non contiene `Relay`, come già `LanEndpoint`: lo rifiuterebbero;
- `VpnProfile.SempreViaHttps` è la scelta «Collegamento»; nei profili vecchi è falso (automatico).

**Il tunnel risponde?**
- se `wg show <tunnel> latest-handshakes` si legge (di solito serve root): un handshake dall'inizio del tentativo, oppure,
  fuori dai tentativi, negli ultimi 180 s;
- altrimenti un ping a `10.66.0.1` (`VpnDefaults.ServerAddress`) con al massimo 2 s, senza root: il server risponde. Solo
  il tempo scaduto (`TimedOut`) vale «non risponde». Un ping che non si può fare (`PingException`,
  `PlatformNotSupportedException`, `Win32Exception` e simili) o un errore della rete del PC (rete o host irraggiungibile e
  simili) vale «non si sa»: non si cambia niente;
- se le `AllowedIPs` del profilo non portano 10.66.0.1 nel tunnel (un server diverso) non si può sapere: niente supervisione,
  come prima.

**Supervisione:**
- solo per un profilo della VPN di RdpManager: un indirizzo in `VpnDefaults.Network` (10.66.0.0/24) e `AllowedIPs` senza
  /0. Con gli altri profili, come nella 1.23.0, si riaccende soltanto il tunnel caduto;
- dopo un'accensione (anche dal pannello, da una sessione o da un'importazione), o con un tunnel acceso che non risponde,
  il controllo gira ogni 5 s finché il tunnel risponde, poi ogni 60 s come prima. Un cambio della rete del PC anticipa il
  controllo; un evento di rete che non cambia la rete letta (`LinuxLocalNetwork.Current`, per esempio il tunnel stesso che
  si accende) si ignora;
- senza rete (nessun gateway IPv4: Wi-Fi spento, PC appena svegliato) il tentativo non avanza: non si cambia modo, non si
  scrive niente e si controlla ogni 60 s. Quando la rete torna il tempo del tentativo riparte da zero;
- ordine: l'endpoint scelto come prima (LAN o pubblico, `VpnEndpointChoice`) in UDP → relay → di nuovo dall'inizio. 20 s in
  UDP, 30 s col relay. Un tunnel che risponde e poi smette ha ancora i suoi 20 o 30 s nel modo in uso prima di cambiare;
- dopo un giro completo a vuoto, 2 minuti di pausa; intanto il tunnel resta nel modo in cui è;
- relay conosciuto per caso: una sola riprova UDP dopo 15 minuti, come su Windows (solo NetworkManager);
- un'accensione fallita si riprova dopo 1, 2, 5 e 15 minuti, poi ogni 15 minuti, senza tetto (dalla 1.26.2; prima si
  smetteva dopo 3 fallimenti di fila); resta lo spegnimento voluto (`StoppedByUser`);
- il registro scrive «Tunnel acceso (…)» solo quando cambia il modo (o dopo una nuova accensione), non a ogni breve caduta;
- la supervisione, come la riaccensione di prima, c'è solo con «Collega da sola all'avvio e se cade» attiva.

**wg-quick:** non si gira in tondo, perché ogni cambio chiede la password. Al massimo due richieste per «pacchetto»: il
passaggio a HTTPS e, se col relay in uso il tunnel non risponde per 30 s, un solo
`pkexec wg set … endpoint <endpoint UDP>` che rimette l'UDP. Poi si aspetta (dalla 1.26.2) un pacchetto nuovo: a ogni
cambio di rete, un'ora dopo l'ultima richiesta, con «Ricollega» o con un'accensione a mano; intanto «VPN ferma: premi
Ricollega», una volta. Le riaccensioni del supervisore, il cambio dell'endpoint quando l'IP del server cambia e la
riaccensione col profilo nuovo della riconferma contano nello stesso pacchetto. Un relay che non si
apre non costa password: si riprova dopo la pausa di 2 minuti, senza rimettere l'UDP già in uso. Un tunnel trovato acceso
all'avvio può essere sul ponte dell'app di prima: lì, dopo la pausa, si rimette l'UDP (una delle due richieste).

**Cambio di rete** (sottoinsieme delle regole Windows):
- nessun IPv4 e nessun gateway in comune con la rete dell'accensione. Contano solo le schede con un gateway, tunnel escluso;
- stabile per 6 s, almeno 60 s tra due riaccensioni;
- con NetworkManager si ricomincia dal primo modo. Con wg-quick il tunnel resta com'è (riaccenderlo chiederebbe la
  password) e i tentativi ripartono da capo, con un pacchetto nuovo di due richieste della password (dalla 1.26.2: il
  relay torna nel giro);
- in tutti e due i casi si dimenticano la risposta «senza relay» e la riprova UDP già fatta.

**Tutto il traffico nel tunnel:** Linux non ha «Uscita da casa». Con `AllowedIPs` /0 non c'è supervisione (sopra). Se le
`AllowedIPs` del profilo coprono comunque l'IPv4 del server del relay (o del proxy) il relay si salta, con una riga nel
registro, come su Android. Con «sempre via HTTPS» si usa allora l'UDP.

**Impostazione e stato:**
- nel pannello marshmelloVPN, «Collegamento: Automatico / Sempre via HTTPS», salvata nel profilo. Con la VPN accesa vale
  subito (con wg-quick: una richiesta della password);
- se nel pannello cambia l'host dell'Endpoint, `Relay` si svuota: per il server nuovo vale di nuovo la regola 3;
- lo stato dice «Accesa via HTTPS» e l'avviso «VPN collegata via HTTPS: la rete blocca WireGuard.» quando il relay è in uso;
- il registro scrive il modo in uso, per esempio «Tunnel acceso (via HTTPS: la rete blocca WireGuard).».

## La riconferma del profilo e il tunnel (RdpManager, Windows e Linux)

La riconferma (rdpm-sync 1.4.0: il PC richiede il suo profilo un minuto dopo l'avvio e poi ogni 15 minuti) serve proprio
quando il tunnel non porta niente: un PC tolto dal server per inattività ha una chiave che il server non conosce più, e un
PC a cui la plancia ha cambiato indirizzo manda pacchetti che il server scarta. Quindi:
- non dipende dal tunnel. Nel giro di controllo della VPN viene per prima, con un blocco di errori suo: un supervisore o un
  ricollegamento che fallisce a ogni giro non la ferma (`LinuxVpnWatchRound`, `VpnWatchRound`);
- la richiesta HTTPS è normale (rotte e DNS del sistema). Va bene l'indirizzo dell'account se il suo host è fuori dalle reti
  del profilo: è il caso normale, `https://server.example.com:8443` e le reti `10.66.0.0/24` che dà il server;
- se l'host dell'account sta nelle reti del profilo (l'indirizzo interno `http://10.66.0.1:8787`, su cui l'accesso ripiega
  quando quello pubblico non risponde, o uno scritto a mano) si usa un indirizzo pubblico salvato: quello di
  `rdpmanager-config.json`, se no quello del collegamento via HTTPS del profilo (regole 1 e 3, `https://host:porta`). È lo
  stesso rdpm-sync dietro Caddy, quindi il token dell'account vale. Se non ce n'è uno fuori dalle reti del profilo il giro
  si salta, con una sola riga nel registro (`VpnReconfirmServer`);
- contano solo le reti della VPN, da /8 in su. Una rete più larga (`0.0.0.0/0`, o `0.0.0.0/1` e `128.0.0.0/1`) vuol dire
  «tutto il traffico» e nessun indirizzo resta fuori: la richiesta va all'indirizzo dell'account come il resto.

**Rischi che restano:**
- **tutto il traffico nel tunnel** (`AllowedIPs` /0 o che comprendono l'IPv4 pubblico del server; il server non lo dà mai,
  succede con un `.conf` importato o un profilo cambiato a mano): la richiesta entra nel tunnel. Col PC tolto o con
  l'indirizzo cambiato non arriva, e non c'è un modo di uscire. Su Linux una sola connessione fuori dal tunnel vorrebbe
  `CAP_NET_ADMIN` (wg-quick e NetworkManager usano un fwmark); il collegamento via HTTPS in questo caso si salta (sopra), e il
  tunnel integrato di Windows non ce l'ha. Rimedio: il PC resta anche senza internet, l'utente spegne la VPN, e la
  riconferma, che gira anche a VPN spenta, lo fa rientrare entro 15 minuti;
- **Linux con wg-quick e un DNS nel profilo** (il server lo manda se ha `RDPM_VPN_DNS`, per esempio `10.66.0.1`): wg-quick
  lo imposta come unico DNS (`resolvconf -x`). Col tunnel che non porta niente nessun nome si risolve: niente riconferma e
  niente internet. Rimedio come sopra. Con NetworkManager e systemd-resolved il DNS del tunnel non prende i nomi pubblici;
  con il solo `resolv.conf` la risposta arriva circa 5 s più tardi. Il tunnel integrato di Windows non imposta il DNS.
  L'indirizzo del server per il tunnel invece non ne dipende più (dopo la 1.26.0): lo cerca RdpManager, e se il DNS non
  risponde usa DNS-over-HTTPS (1.1.1.1 e 8.8.8.8) o l'ultimo IP con cui il tunnel ha risposto (`VpnEndpointResolver`).

## Rilasci

- rdpm-sync 1.3.0, sul NAS;
- marshmelloVPN Windows 2.4.0;
- marshmelloVPN Android 1.1.0;
- RdpManager per Linux, nella versione dopo la 1.23.0.

I client nuovi funzionano anche con un server senza relay (regola «Server senza relay»). I client vecchi non cambiano.
