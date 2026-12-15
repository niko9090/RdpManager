# PC inattivi, IP fisso, modifica ed eliminazione dalla plancia

Data: 14/12/2026. Riguarda rdpm-sync (server), marshmelloVPN per Windows e Android, RdpManager per Windows e Linux.

## Perché

La rete marshmelloVPN ha 253 indirizzi (10.66.0.2–254) e l'elenco della plancia cresce con ogni PC registrato, anche
quelli che non esistono più. L'utente vuole che:

- i PC che non si vedono da tempo perdano l'indirizzo e spariscano dall'elenco da soli;
- quelli a cui l'indirizzo è stato **fissato dalla plancia** restino sempre, con lo stesso indirizzo;
- dalla plancia si possa **modificare** ed **eliminare** ogni PC («massima personalizzazione»).

## Regole del server (rdpm-sync 1.4.0)

### Ultimo contatto

L'ultimo contatto di un PC è il più recente fra:
- l'ultima registrazione o riconferma (`POST /v1/vpn/devices`), già salvata in `last_seen_utc`;
- l'ultimo handshake WireGuard (`wg show wg0 latest-handshakes`).

Gli handshake si perdono quando il tunnel riparte, quindi il server li **salva nel database**. Ogni 5 minuti, e una
volta 1 minuto dopo l'avvio, porta `last_seen_utc` all'handshake se questo è più recente. Un PC senza `last_seen_utc`
(registrato prima di questa colonna) conta dalla data di registrazione.

### Scadenza

- **Soglia:** «giorni senza contatto», 30 di base. Si imposta con `RDPM_SYNC_VPN_EXPIRY_DAYS` e si cambia dalla plancia
  (solo amministratori). Il valore della plancia vale più della variabile; 0 vuol dire «mai». Valori ammessi: da 0 a 3650.
- **Cosa succede:** subito dopo l'aggiornamento degli handshake, ogni PC **senza IP fisso** con ultimo contatto più vecchio
  della soglia viene tolto: niente più riga nel database, peer tolto da wg0.conf e dal tunnel, indirizzo di nuovo libero.
  Nel registro: `VPN: tolto <utente>/<nome> (<indirizzo>): nessun contatto dal <data>`.
- **Sicurezza:** se il server non riesce a leggere gli handshake (wg assente, errore o tempo scaduto), quel giro **non
  toglie niente**. Così un guasto di lettura non svuota l'elenco.
- I peer messi a mano in wg0.conf, fuori dal blocco gestito, non scadono mai e non si toccano.
- **Partenza morbida:** quando la migrazione aggiunge la colonna `fixed_ip` (al primo avvio della 1.4.0, una volta sola
  per database), `last_seen_utc` di tutti i PC esistenti diventa «adesso» se è vuoto o più vecchio. Così il primo giro
  non toglie i PC spenti da tempo, e c'è tempo (la soglia intera) per fissare l'IP di quelli importanti.

### IP fisso

- Nuova colonna `vpn_devices.fixed_ip` (0/1, 0 di base). Un PC con IP fisso non scade mai.
- Si accende e si spegne dalla plancia.

### Ritorno di un PC tolto

`POST /v1/vpn/devices` accetta un campo facoltativo `address` («10.66.0.N» o «10.66.0.N/32»): l'indirizzo che il PC
aveva. Vale **solo se si crea una riga nuova**, cioè quando la chiave non è registrata.
Si usa se è valido (N da 2 a 254), libero nel database e non usato dai peer messi a mano; altrimenti si prende il primo
libero come oggi. Così un PC che torna dopo la scadenza riprende di solito il suo indirizzo.

**Nome già preso.** Con `address` (riconferma o ritorno) il nome **non sostituisce mai la chiave di un altro PC**: se la
chiave non è registrata e il nome c'è già nell'account, si crea una riga nuova col primo nome libero «<nome>-2»,
«<nome>-3»… (nei 64 caratteri, accorciando il nome se serve; stesse regole del nome) e la risposta porta il nome nuovo.
Senza `address` (prima registrazione) lo stesso nome con una chiave nuova sostituisce la chiave come prima (PC
reinstallato).

**Chiave di un peer messo a mano.** Se la chiave non è registrata ma è di un peer messo a mano in wg0.conf (fuori dal
blocco gestito), la risposta è 409 `key_in_use`, «Questa chiave è di un PC messo a mano nel server.», e non si crea né
cambia niente: vale per la prima registrazione e per la riconferma. Se wg0.conf non si legge, 503 `vpn_unavailable`.

### Plancia web (/vpn)

Chi può fare cosa:
- **amministratore** (`RDPM_SYNC_WEB_ADMINS`): ogni PC;
- **chiunque altro:** i PC del proprio account.

Ogni scheda di un PC gestito mostra:
- nome, stato, indirizzo, l'etichetta «IP fisso» se c'è, l'account (solo agli amministratori), l'ultimo contatto;
- se non ha IP fisso e la scadenza è accesa: «Si toglie dalla rete il <data> se non si collega prima».

**Modifica** (un `<details>` dentro la scheda, POST `/vpn/pc/modifica` con token CSRF). Campi:
- nome (stesse regole di oggi, unico nell'account; i file in attesa seguono il nome come nella rinomina);
- indirizzo (10.66.0.N con N da 2 a 254, libero fra i PC gestiti e fra i peer a mano);
- casella «IP fisso: non togliere mai questo PC»;
- account proprietario, solo per gli amministratori: un menu con gli account, e il nome deve essere libero nell'account di
  arrivo.

Dopo il salvataggio il server riscrive wg0.conf e applica al tunnel. Se l'indirizzo è cambiato, la pagina avvisa:
«Il PC prende l'indirizzo nuovo alla prossima riconferma (entro 15 minuti) o al riavvio della VPN».

**Elimina** (POST `/vpn/pc/elimina`) toglie il PC come la revoca di oggi, ma la può fare anche il proprietario. Il
messaggio di conferma dice: «Se il PC è ancora acceso e collegato all'account, si registrerà di nuovo da solo».
La vecchia rotta `/vpn/revoca` resta e fa la stessa cosa.

**Impostazioni** (solo amministratori, POST `/vpn/impostazioni`): «Togli i PC senza contatto da N giorni (0 = mai)».

I peer messi a mano restano in sola lettura, con la nota «messo a mano in wg0.conf: si modifica solo lì».

Ogni errore (nome non valido, nome già usato, indirizzo occupato o fuori rete, account inesistente, PC non trovato,
WireGuard che non risponde) torna alla plancia con un messaggio chiaro. In caso di errore di WireGuard il database
torna com'era.

### API per le app

`GET /v1/vpn/overview` aggiunge a ogni PC `fixedIp` (bool) ed `expiresUtc` (data, o null se non scade). Sono campi in
più: le app vecchie li ignorano.

## Regole delle app: la riconferma

Il PC chiede di nuovo il suo profilo al server, con `POST /v1/vpn/devices` e il corpo
`{ name: <nome del profilo>, publicKey: <sua chiave>, address: <suo indirizzo senza /32> }`.

**Quando:**
- 1 minuto dopo l'avvio della VPN o del servizio;
- poi ogni 15 minuti, finché il PC è nell'account (accesso fatto, token o password salvati) e il profilo è completo.

**Esiti:**
- **risposta buona (200 o 201):**
  - se l'indirizzo è diverso da quello del profilo, si applica il profilo ricevuto, si salva e si **riaccende il tunnel**
    con l'indirizzo nuovo;
  - se cambia solo il nome, o altri campi che non toccano il tunnel, si salva senza riaccendere;
  - se non cambia niente, non si fa nulla.
- **401 `unauthorized`:** nuovo accesso come già si fa, poi un solo nuovo tentativo.
- **409** (`key_in_use`: il PC è stato spostato in un altro account, o la sua chiave è di un peer messo a mano nel server;
  `too_many_devices`, `network_full`), **503**, errori
  di rete: non si cambia niente e si riprova al giro dopo. La stessa riga di registro non si ripete a ogni giro.
- I profili importati da file senza account non si riconfermano.

Così:
- un PC tolto per inattività torna da solo nella rete appena si riaccende, di solito con lo stesso indirizzo;
- un cambio di indirizzo o di nome fatto dalla plancia arriva al PC entro 15 minuti;
- un PC eliminato dalla plancia ma ancora in uso si registra di nuovo da solo.

## Fuori da questo lavoro

- Modificare o eliminare dalla plancia i peer messi a mano in wg0.conf.
- Bloccare per sempre un PC: per quello si elimina o si disattiva l'account.
- Modificare l'indirizzo o l'IP fisso dalle plance dentro le app (lì restano rinomina ed eliminazione dei propri PC).
