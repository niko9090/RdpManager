# marshmelloVPN: collegamento di riserva via HTTPS

Data: 2026-12-09. Riguarda il server rdpm-sync (questo repository), marshmelloVPN per Windows
(`C:\Users\utente\Documents\marshmelloVPN`) e marshmelloVPN per Android (`C:\Users\utente\Documents\marshmelloVPN-android`).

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
- il relay non si prova più finché gli indirizzi IPv4 locali non cambiano, e comunque per al massimo 1 ora. Quelle
  risposte possono venire anche da un proxy aziendale;
- una riga nel registro: «Il server non ha risposto al collegamento via HTTPS (HTTP <codice>): se il server non è
  aggiornato va aggiornato.»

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

## Rilasci

- rdpm-sync 1.3.0, sul NAS;
- marshmelloVPN Windows 2.4.0;
- marshmelloVPN Android 1.1.0.

I client nuovi funzionano anche con un server senza relay (regola «Server senza relay»). I client vecchi non cambiano.
