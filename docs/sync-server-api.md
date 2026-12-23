# Server di sincronizzazione (rdpm-sync): contratto per il cliente

Versione del contratto: **v1**. Codice del server: `server/rdpm-sync/`. Il cliente (RdpManager) implementa
solo ciò che è scritto qui; il file `server/rdpm-sync/ClientKeys.cs` è l'implementazione di riferimento
della cifratura (in C#, riusabile così com'è) e i test del server ne fissano i risultati.

Idea: **stesso account = stesso documento**. Il documento è l'esportazione `.rdpm` di RdpManager
(connessioni, cartelle, profili di credenziali, testi rapidi, opzionalmente impostazioni), cifrata dal cliente.
Il server conserva un blocco opaco per account, con una versione per evitare sovrascritture.

## 1. Generalità

- Base URL configurabile dall'utente, es. `http://192.0.2.10:8787` (LAN o VPN WireGuard). Nessun prefisso.
- Tutte le risposte JSON sono UTF-8, nomi in camelCase. Il documento viaggia come `application/octet-stream`.
- Errori: stato HTTP appropriato e corpo
  `{"error":"<codice>","message":"<testo in italiano>","currentEtag":null|"\"v3\"","retryAfterSeconds":null|N}`.
  Il cliente decide in base a `error`, mai al testo.
- Autenticazione (tutti gli endpoint `/v1/*` tranne `login` e `admin`): `Authorization: Bearer <token>`.
  Token mancante, scaduto o revocato → `401 unauthorized` con `WWW-Authenticate: Bearer`: il cliente rifà il login.
- Dimensione massima del documento: 8 MB (configurabile; oltre → `413 too_large`).

## 2. Cifratura lato cliente

La password dell'account **non lascia mai il PC**. Dalla password si derivano due chiavi indipendenti: una per
accedere al server (il «segreto di accesso»), una per cifrare il documento (che il server non conosce).

Dati: `utente` = nome utente senza spazi ai bordi e in minuscolo (`ToLowerInvariant`), `password` = testo UTF-8.

1. `salt = SHA-256( UTF8("rdpm-sync/v1/salt/" + utente) )` — 32 byte, deterministico (serve per non dover
   chiedere il sale al server prima del login).
2. `master = PBKDF2-HMAC-SHA256( UTF8(password), salt, 600000 iterazioni, 32 byte )` — stessa KDF e stesso numero
   di iterazioni dell'esportazione `.rdpm` (`RdpmFile.DefaultIterations`).
3. `segretoAccesso = Base64( HKDF-SHA256( ikm = master, salt = vuoto, info = "rdpm-sync/v1/auth", 32 byte ) )`
   (44 caratteri). È ciò che si manda al server nel campo `password`.
4. `chiaveCifratura = HKDF-SHA256( ikm = master, salt = vuoto, info = "rdpm-sync/v1/enc", 32 byte )`.
5. Il server custodisce `segretoAccesso` solo come hash PBKDF2-SHA256 con sale casuale: chi rubasse il database
   non ha né la password né la chiave di cifratura.

In .NET: `Rfc2898DeriveBytes.Pbkdf2(...)` e `HKDF.DeriveKey(HashAlgorithmName.SHA256, master, 32, info: ...)`;
vedi `ClientKeys.cs`. Conviene derivare **una volta** all'accesso (richiede circa mezzo secondo) e tenere in
memoria la `chiaveCifratura` per la sessione, senza mai scriverla su disco; sul disco resta solo il token
(protetto con DPAPI come le altre password).

### Vettori di prova (devono coincidere)
`utente = "mario"`, `password = "correct horse battery staple"`:

- `segretoAccesso` = `LYH1gkWICwAF8nBgnDp+hpjco7z+BEnEW50myOk2GcA=`
- `chiaveCifratura` (hex) = `8b1035aaa59eca1969dcc4ff5176b960a45eddcddb2fe37b42b4cb66269aee13`

### Formato del blob (il documento sul server)

```
byte 0        : versione del formato = 0x01
byte 1..12    : nonce casuale (12 byte), nuovo a ogni salvataggio
byte 13..N-17 : testo cifrato AES-256-GCM
ultimi 16 byte: tag GCM
```
- AAD (dati autenticati, non cifrati): `UTF8("rdpm-sync/v1/doc/" + utente)`: un blob non si può spostare su un altro account.
- Testo in chiaro: **il file `.rdpm` come lo produce `RdpmFile.Export(doc, filePassword: <password dell'account>, includeSettings: …)`**,
  in UTF-8. Le password delle connessioni e dei profili sono quindi protette due volte (cifrate nel `.rdpm`
  con la password dell'account, poi l'intero file cifrato nel blob), e il blob decifrato è un normale `.rdpm`
  apribile con *Importa*. Al ritorno: `Open` del blob, poi `RdpmFile.Import(testo, password)`.
- Versione del formato sconosciuta (byte 0 ≠ 1) o tag errato: il cliente non sovrascrive niente e avvisa
  («documento non leggibile: password diversa o dati danneggiati»).
- Il server accetta solo blob di almeno 29 byte; non può verificarne il contenuto.

## 3. Endpoint

### `GET /health`
Senza login. `200 {"status":"ok","version":"1.3.0","relay":true}`. `relay` (dalla 1.3): il server ha il collegamento della VPN
via HTTPS (`GET /v1/vpn/relay`); un server più vecchio non ha il campo. `isolation` (dalla 1.6):
`{"applied":true,"current":true,"appliedUtc":"…","text":"separazione applicata"}` dice se il contenitore wireguard ha
applicato la separazione di rete fra account (`applied`) e se sono le ultime regole scritte dal server (`current`);
`text` dice il motivo quando no («separazione non applicata: …», «separazione spenta …», una rete che contiene quella
della VPN, la rete di casa sconosciuta). Sempre `200`. Da fuori `isolation` ha solo `applied` e `current`: `text` (che può
contenere gli errori di iptables) e `appliedUtc` arrivano solo dalla VPN o dal server stesso, cioè da loopback senza
`X-Forwarded-For`, `Forwarded`, `X-Forwarded-Host`, `X-Forwarded-Proto` e `X-Real-IP` (per esempio
`curl http://127.0.0.1:8787/health` nella rete del contenitore; Caddy aggiunge sempre `X-Forwarded-For`).

### `POST /v1/login`
Richiesta: `{"username":"mario","password":"<segretoAccesso>","deviceName":"PC-Ufficio"}` (`deviceName` facoltativo, max 64).

| Stato | Significato |
|---|---|
| 200 | `{"token":"rdpm_…","tokenType":"Bearer","expiresUtc":"2026-02-01T12:00:00+00:00","username":"mario","mustChangePassword":false,"generation":1}` (`generation`: sale a ogni cambio o reimpostazione della password; `mustChangePassword`: vero dopo una reimpostazione con password provvisoria) |
| 400 `invalid_request` | campi mancanti o `password` non di 16–256 caratteri |
| 401 `invalid_credentials` | utente inesistente o password sbagliata (stessa risposta) |
| 401 `password_changed` | il segreto è quello **precedente** dell'account: la password è stata cambiata, accedere con la nuova. Non conta come tentativo sbagliato (un PC rimasto con la password vecchia non blocca l'account). Dopo una reimpostazione il «precedente» resta la password di prima della reimpostazione, anche quando l'utente ha già scelto la sua o l'account è stato reimpostato di nuovo (dalla 1.2.2): la provvisoria non diventa mai «precedente» |
| 429 `too_many_attempts` | troppi tentativi sbagliati; intestazione `Retry-After` (secondi) e `retryAfterSeconds` |

Il token dura 30 giorni (configurabile), si può revocare, e il server ne conserva solo l'hash. Limite tentativi:
5 falliti in 15 minuti per la coppia indirizzo+utente (poi blocco anche con la password giusta), 30 per
indirizzo, 20 per utente; un accesso riuscito azzera il contatore della coppia. Il nome utente non distingue
maiuscole e minuscole.

### `GET /v1/session`
`200 {"username":"mario","expiresUtc":"…"}`: serve a sapere se il token vale ancora. `401` se no.

### `POST /v1/logout`
Revoca il token usato. `204`.

### `POST /v1/logout-all`
Revoca tutti i token dell'account (tutti i PC dovranno rifare il login). `200 {"revoked":N}`.

### `GET /v1/document`
Le risposte `200`, `304` e `404` (e quelle di `PUT`, anche `409`) portano `X-Rdpm-Generation: <n>`: la generazione **attuale**
dell'account. Un cliente che ha in cache una generazione più bassa sa che la password è cambiata altrove.

Le risposte `200` e `304` (e il `PUT` riuscito) portano anche `X-Rdpm-Document-Generation: <n>`: la generazione con cui il
documento è stato **scritto**. Più bassa di `X-Rdpm-Generation` = il documento è di prima dell'ultimo cambio o reimpostazione
della password, quindi cifrato con una password precedente: il cliente che non lo decifra lo può sostituire (con `If-Match`).
Un documento della generazione attuale che non si decifra è danneggiato e non si sostituisce.

**Clienti vecchi (dalla 1.2.1).** `GET` e `PUT /v1/document` vogliono la richiesta con `X-Rdpm-Sync: 2` (cliente che conosce la
generazione: RdpManager 1.23 e successivi) quando la generazione dell'account è maggiore di 1; senza, `409 client_too_old`
(«Questa versione di RdpManager è troppo vecchia per questo account: aggiornala (serve la 1.23 o più nuova).») e nulla cambia.
Un RdpManager vecchio unirebbe col suo stato di prima un documento rifatto da un altro PC dopo il cambio di password e
cancellerebbe connessioni. Gli account alla generazione 1 (mai cambiata la password) funzionano come prima con ogni cliente.

| Stato | Significato |
|---|---|
| 200 | corpo = blob; intestazioni `ETag: "v3"`, `Last-Modified` e `X-Rdpm-Document-Generation` |
| 304 | se `If-None-Match` è uguale all'ETag attuale (nessun corpo) |
| 404 `no_document` | l'account non ha ancora un documento |
| 409 `client_too_old` | generazione dell'account maggiore di 1 e richiesta senza `X-Rdpm-Sync: 2` |

### `PUT /v1/document`
Corpo = blob (`application/octet-stream`). **La condizione è obbligatoria**:
- primo salvataggio: `If-None-Match: *`
- aggiornamento: `If-Match: "v3"` con l'ETag **letto per ultimo** dal cliente (da `GET` o dal `PUT` precedente).

| Stato | Significato |
|---|---|
| 201 | creato; `ETag: "v1"` e `X-Rdpm-Document-Generation`, corpo `{"etag":"\"v1\"","version":1}` |
| 200 | aggiornato; `ETag: "v4"`, corpo `{"etag":"\"v4\"","version":4}` |
| 409 `conflict` | la versione è cambiata (un altro PC ha salvato): nulla è stato scritto; `ETag` e `currentEtag` indicano la versione attuale (`null` se il documento non esiste) |
| 409 `client_too_old` | come per `GET`: generazione dell'account maggiore di 1 e richiesta senza `X-Rdpm-Sync: 2` |
| 400 `invalid_etag` | `If-Match` non nel formato `"vN"`, o mescolato con `If-None-Match` |
| 400 `invalid_document` | corpo troppo corto (< 29 byte) |
| 413 `too_large` | oltre il limite |
| 428 `precondition_required` | manca `If-Match`/`If-None-Match` |

### `POST /v1/account/password` (Bearer)
Corpo: `{"currentSecret":"…","newSecret":"…","document":"<base64>","documentEtag":"\"v3\""}`. I due segreti sono derivati dal cliente
come quello del login (16–256 caratteri). `document` (blob già cifrato con la password **nuova**) e `documentEtag` (ETag letto per
ultimo) sono facoltativi, ma obbligatori se l'account ha un documento della generazione attuale. Il cambio è atomico: segreto,
generazione, documento e revoca degli altri token (resta valido solo quello della richiesta).

Dopo una reimpostazione il documento rimasto è di una generazione precedente (cifrato con la password di prima, che con la
provvisoria non si legge): il cambio dalla provvisoria si accetta anche **senza** `document`, e quel documento resta com'è. Così può
uscire dalla provvisoria anche un cliente che il documento non lo sa rifare (marshmelloVPN); il primo RdpManager che si collega con la
password nuova lo trova illeggibile e di una generazione precedente, e lo sostituisce (`If-Match`) con il suo elenco unito. Se
invece `document` c'è, sostituisce quello di prima senza controllo di versione. RdpManager 1.23, finché usa la provvisoria, non scrive
mai il documento (chi ha reimpostato la password la conosce): lo manda solo nella richiesta di cambio, già cifrato con la password
nuova.

Uscendo da una password provvisoria il segreto precedente non cambia: resta quello di prima della reimpostazione (vedi
`password_changed` nel login).

| Stato | Significato |
|---|---|
| 200 | `{"etag":"\"v4\"" \| null,"generation":2}`, con `X-Rdpm-Generation` |
| 400 `invalid_request` | segreti mancanti o di lunghezza non valida |
| 400 `invalid_document` / `invalid_etag` / 413 `too_large` | come per `PUT /v1/document` |
| 400 `same_password` | il segreto nuovo è uguale a quello attuale o al precedente |
| 401 `invalid_credentials` / `password_changed` / 429 | `currentSecret` sbagliato, con gli stessi limiti del login |
| 409 `document_required` | l'account ha un documento della generazione attuale: serve quello cifrato con la password nuova |
| 409 `conflict` | `documentEtag` non è più quello attuale (`currentEtag`): rileggere, unire, riprovare |

L'ETag si rimanda tale e quale. Oggi è `"v<numero>"` e il numero sale a ogni scrittura: RdpManager 1.23 lo confronta con
quello dell'ultima sincronizzazione e, se è **più basso** (documento sparito e ricreato, o server ripristinato da un backup),
unisce senza la base di prima (niente cancellazioni). Un ETag in un altro formato vale solo per l'uguaglianza.

#### Comportamento del cliente consigliato
1. All'avvio e a intervalli: `GET` con `If-None-Match: <ultimo ETag>`; se `200`, decifrare, **unire** al documento
   locale (`RdpmFile.ApplyImport` in modalità unione, o la logica della sincronizzazione su cartella) e ricordare l'ETag.
2. Dopo una modifica locale: costruire il `.rdpm`, cifrare, `PUT` con `If-Match`. Se `409`: rifare `GET`,
   unire, ritentare (al massimo qualche volta, poi avvisare).
3. `401`: rifare il login con la password dell'account (se la si è tenuta in memoria) o chiederla.
4. Server non raggiungibile: lavorare in locale e ritentare; mai perdere modifiche locali.
5. Cancellazioni: l'unione di due `.rdpm` non sa cancellare; il cliente deve gestire le cancellazioni come
   fa già la sincronizzazione su cartella (o confrontando con l'ultimo stato sincronizzato).

## 4. Amministrazione

Gli endpoint `/v1/admin/*` richiedono l'intestazione `X-Admin-Key: <RDPM_SYNC_ADMIN_KEY>`. Se la variabile non è
impostata rispondono `503 admin_disabled`; chiave sbagliata `401 unauthorized` (dopo 10 errori dallo stesso
indirizzo `429`). Non servono al cliente di tutti i giorni.

- `POST /v1/admin/accounts` `{"username":"mario","password":"<segretoAccesso>"}` → `201 {"username":"mario"}`;
  `400 invalid_username` (3–64 caratteri tra lettere, cifre, `.` `_` `-` `@`); `400 invalid_password`; `409 account_exists`.
- `GET /v1/admin/accounts` → `200 [{"username","createdUtc","disabled","hasDocument"}]`.
- `DELETE /v1/admin/accounts/{username}` → `204`, o `404 not_found`. Toglie anche token e documento.

**Reimposta password dal web.** Gli utenti in `RDPM_SYNC_WEB_ADMINS` vedono nella plancia `/vpn` la sezione «Account» con il pulsante
«Reimposta password» (`POST /vpn/account/reimposta`, campi `csrf` e `utente`, solo con l'accesso web). Il server genera una password
provvisoria (4 gruppi di 4 caratteri tra minuscole e cifre non ambigue, es. `k7mq-x2pd-hn4r-w9tc`), la mostra una sola volta nella
risposta (niente reindirizzamento, non finisce in nessun indirizzo né nel registro), revoca tutti i token dell'account e lo obbliga a
sceglierne una nuova al primo accesso (`mustChangePassword`). La vecchia password dà `401 password_changed`, anche dopo che l'utente
ha scelto la sua e dopo una seconda reimpostazione di fila (dalla 1.2.2). Rifiutati: non
amministratore `403`, `csrf` mancante o sbagliato `400`, il proprio account `400` (si usa «Cambia password»), utente inesistente `404`.

Il modo più semplice per creare un account resta il comando sul server (deriva il segreto da sé):
`docker exec -it rdpm-sync dotnet rdpm-sync.dll crea-account mario`.

## 4b. Registrazione dall'app e VPN (dalla 1.1)

### `POST /v1/register`
Come `POST /v1/admin/accounts`, ma senza chiave di amministrazione: `{"username","password":"<segretoAccesso>","registrationCode":"..."}`.
Attiva solo se il server ha `RDPM_SYNC_OPEN_REGISTRATION=1` o `RDPM_SYNC_REGISTRATION_CODE`; altrimenti `403 registration_disabled`.
Con il codice impostato, codice mancante o sbagliato = `403 invalid_registration_code`. Altri errori come per l'amministrazione
(`400 invalid_username`, `400 invalid_password`, `409 account_exists`); 10 tentativi per indirizzo ogni 15 minuti, poi `429`.

### File di configurazione del client
L'app non chiede mai la chiave di amministrazione: registra con `POST /v1/register`. Indirizzo e codice di registrazione
possono stare in `rdpmanager-config.json` (accanto a `RdpManager.exe`, in `%APPDATA%\RdpManager`, oppure importato dal dialogo
dell'account con «Importa configurazione…»):

```json
{
  "server": "https://vpn.example.com:8443",
  "urlInterno": "http://10.66.0.1:8787",
  "codiceRegistrazione": "codice-lungo-e-casuale",
  "vpnEndpoint": "vpn.example.com:51820"
}
```

Campi tutti facoltativi (almeno uno); chiavi che cominciano con `_` = commenti; `server` senza schema vale `https://`.
`urlInterno` (facoltativo) è l'indirizzo del server dentro la VPN, da cui l'app legge l'elenco dei PC e apre la
plancia web; se manca vale `http://10.66.0.1:8787` (o l'indirizzo dell'account, se è già un `10.66.0.N` o su questo PC).
`codiceRegistrazione` è il valore di `RDPM_SYNC_REGISTRATION_CODE`. Sul server di chi gestisce, `server/crea-config-client.ps1`
lo genera da `config/locale.json`.

### VPN: `/v1/vpn/devices` (Bearer)
Il PC genera la coppia di chiavi WireGuard e manda **solo la chiave pubblica**. `503 vpn_disabled` se il server non gestisce WireGuard.
- `POST /v1/vpn/devices` `{"name":"Ufficio","publicKey":"<base64, 44 car.>"}` → `201` (nuovo) o `200` (già presente):
  `{"name","address":"10.66.0.N/32","serverPublicKey","endpoint":"vpn.example.com:51820","allowedIPs":"10.66.0.0/24","dns":"","persistentKeepalive":25}`.
  `name`: 1–64 caratteri tra lettere, cifre, spazio, `.` `_` `-`. Idempotente: stessa chiave = stesso peer; stesso nome con chiave
  nuova = stesso indirizzo e chiave sostituita. Errori: `400 invalid_name`, `400 invalid_public_key`, `409 key_in_use` (chiave di
  un altro account), `409 too_many_devices`, `409 network_full`, `503 vpn_unavailable` (WireGuard non risponde: nulla è salvato).
  Dalla 1.4 il corpo può avere anche `"address":"10.66.0.N"` (o `10.66.0.N/32`): l'indirizzo che il PC aveva. Vale solo
  quando si crea una riga nuova (chiave non registrata e nome assente nell'account) e se è valido (N da 2 a 254), libero
  nel database e non usato dai peer messi a mano; altrimenti si prende il primo libero, senza errore. Ogni richiesta vale
  come contatto: un PC senza contatto da più di `RDPM_SYNC_VPN_EXPIRY_DAYS` giorni (30 di base, 0 = mai; la plancia può
  cambiarlo) e senza IP fisso viene tolto dal server, quindi il client la ripete (riconferma) ogni 15 minuti.
- `GET /v1/vpn/devices` → `200 [{"name","address","publicKey","createdUtc"}]`, solo i PC dell'account.
- `GET /v1/vpn/overview` → `200 {"network","lanEndpoint","vpnRequired","devices":[{"name","address","connected","lastContact","deviceId",
  "owner","fixedIp","expiresUtc"}]}`: fino alla 1.5 tutti i PC della VPN, anche quelli messi a mano in `wg0.conf` (con
  `owner` vuoto); **dalla 1.6 solo i PC dell'account del token**, anche per un amministratore (tutti li vede solo nella
  plancia web, per gestirli), e niente peer messi a mano, che non sono di nessun account. Gli account non si vedono fra
  loro. **Dalla 1.6 l'elenco lo vede solo chi arriva dalla VPN** (vedi «Solo dalla VPN» qui sotto): allora
  `"vpnRequired": false`. Da fuori `200` con `"devices": []` e `"vpnRequired": true`; `network` e `lanEndpoint` ci sono lo
  stesso. Senza token valido `401`, come sempre. Un server più vecchio della 1.6 non manda `vpnRequired`.
  `fixedIp` (bool, dalla 1.4): IP fisso acceso dalla plancia, il PC non scade mai. `expiresUtc` (dalla 1.4): quando il PC
  si toglie dalla rete se non si collega prima (ultimo contatto più i giorni), `null` se non scade (IP fisso, scadenza
  spenta, peer messo a mano). Campi in più: i client che non li conoscono li ignorano.
- `DELETE /v1/vpn/devices/{name}` → `204`, o `404 not_found` (anche se il PC è di un altro account).
- `POST /v1/vpn/devices/{name}/rename` `{"name":"Studio"}` → `200 {"name":"Studio","address":"10.66.0.N/32"}`. Rinomina un PC
  dell'account (anche da un altro PC dello stesso account): chiave e indirizzo restano, il nome nuovo compare a tutti in
  `GET /v1/vpn/devices`; i file in attesa destinati a quel PC passano al nome nuovo; l'etichetta `# PC:` in `wg0.conf` si
  aggiorna (se WireGuard non risponde il rinomina vale lo stesso: l'etichetta è solo un commento). Il nome nuovo segue le regole
  della registrazione (spazi in testa e in coda tolti); cambiare solo maiuscole e minuscole dello stesso PC è permesso. Errori:
  `400 invalid_name`, `404 not_found` (`{name}` non è un PC dell'account, anche se è di un altro), `409 name_taken` (un altro PC
  dell'account ha già quel nome, senza distinguere maiuscole). Un PC rinominato che si registra di nuovo con il nome vecchio e la
  stessa chiave riceve `200` con il profilo e il nome nuovo, senza doppioni: il client deve usare il `name` della risposta.
- `POST /v1/vpn/devices/{name}/sposta` `{"fromUsername":"vecchio","fromSecret":"…"}` (Bearer del **nuovo** account) → `200
  {"name":"Studio","address":"10.66.0.N/32"}`. Passa al nuovo account il PC `{name}` del vecchio account, di cui si danno le
  credenziali: chiave e indirizzo restano (il tunnel non cambia), il PC conserva il nome. Errori: `400 invalid_request`, `400
  same_account` (stesso account del token), `401`/`429` dalle credenziali del vecchio account (stessi limiti del login),
  `404 not_found` (`{name}` non è un PC del vecchio account), `409 name_taken` (il nuovo account ha già un PC con quel nome:
  nulla si sposta).

### Solo dalla VPN (dalla 1.6)
Una richiesta arriva **dalla VPN** se l'indirizzo della connessione TCP (quello vero, con gli IPv4 scritti come IPv6
`::ffff:a.b.c.d` riportati a IPv4) è quello di un PC della VPN che il server gestisce, da `10.66.0.2` a `10.66.0.254`:
`10.66.0.1` è il server stesso e non conta. Non si guardano mai `X-Forwarded-For` né altre intestazioni: chi passa dal
proxy HTTPS arriva da `127.0.0.1` o dalla rete di Docker (`172.16.0.0/12`), quindi è sempre «da fuori», qualunque
intestazione mandi. Con `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` invece ASP.NET prende l'indirizzo da `X-Forwarded-For`
e la regola non vale più: il server lo scrive nel registro all'avvio, e la variabile va tolta.
- Solo dalla VPN: l'elenco di `GET /v1/vpn/overview`, `GET /v1/vpn/hosts` (qui sotto) e la plancia web, cioè ogni
  percorso `/vpn…` (accesso in GET e POST, `/vpn/entra`, `/vpn`, tutte le POST di modifica, uscita). Da fuori la plancia
  risponde `403` con una pagina «La plancia si apre solo da un PC o da un telefono con la VPN accesa.», senza modulo di
  accesso né elenco, e prima di guardare cookie, codici o password: non conta fra i tentativi sbagliati, un codice di
  `/v1/web/link` non si consuma e una sessione resta valida.
- Uguale da dentro e da fuori: login, registrazione, sessione, uscita, password, documento, `GET`/`POST`/`DELETE` e
  rinomina/sposta di `/v1/vpn/devices` (solo i PC dell'account), `POST /v1/web/link`, file, relay. `/health` risponde
  da fuori, ma senza il testo della separazione (vedi sopra).
- Plancia web, per chi non è amministratore: un PC di un altro account è «PC non trovato.» (`404`), come uno che non
  esiste, e un indirizzo occupato (da un altro PC, da un peer messo a mano o liberato da poco da un altro account) è
  solo «Indirizzo non disponibile» (`409`). Gli amministratori vedono il motivo.
- Un indirizzo liberato da un account (PC eliminato, tolto per inattività, cambio d'indirizzo) non va a un altro account
  per 2 minuti: `POST /v1/vpn/devices` gliene dà un altro anche se lo chiede con `address`. Lo stesso account lo
  riprende subito.
- L'app legge l'elenco sempre e solo da `http://10.66.0.1:8787` (o da `urlInterno` del file di configurazione), con lo
  stesso token, senza mai ripiegare sull'indirizzo pubblico:
  - prima guarda se la scheda della VPN di quel PC ha un indirizzo `10.66.0.N`. Conta solo la scheda della VPN nostra
    («marshmelloVPN», «RdpManagerVPN» di marshmelloVPN 2.x, il tunnel integrato «RdpManager»; su Linux anche
    un'interfaccia con DEVTYPE=wireguard): lo stesso indirizzo su un'altra scheda, per esempio una LAN con la stessa
    rete, non conta. Se no, non manda niente (né richiesta né token) e mostra «L'elenco dei PC si vede solo con la VPN
    accesa.»;
  - la richiesta parte da quell'indirizzo, legata al socket, e mai attraverso un proxy. Vale per ogni chiamata dell'app
    verso un indirizzo `10.66.0.N`;
  - se non risponde nessuno in pochi secondi: «Il server non risponde dentro la VPN: riprova fra poco.»;
  - se risponde `401`, o `vpnRequired: true`: «Il server non riconosce la VPN di questo PC: riprova fra poco.», e una riga
    nel registro. Su `401` dall'indirizzo interno l'app non rifà l'accesso: un token nuovo lo chiede solo all'indirizzo
    dell'account.
- «Amministrazione» nell'app si apre solo se in quel momento la scheda della VPN del PC ha un indirizzo `10.66.0.N`;
  altrimenti non chiede nemmeno il codice di `POST /v1/web/link`.

### Nomi per il file hosts: `GET /v1/vpn/hosts` (senza login, solo dalla VPN; dalla 1.6)
Per marshmelloVPN per Windows, il cui servizio (SYSTEM) scrive i nomi `.vpn` nel file hosts: li chiede al server invece
di leggerli da un file che ogni utente del PC può cambiare.
- Senza token: un `Authorization` mandato lo stesso non conta. Il server riconosce il PC dall'indirizzo vero della
  connessione nel tunnel (`10.66.0.N`, stessa regola di «Solo dalla VPN»: mai `X-Forwarded-For`, e `10.66.0.1` non
  conta), che WireGuard lega alla chiave del PC.
- `200 {"hosts":[{"name":"Ufficio","address":"10.66.0.2"},{"name":"Casa","address":"10.66.0.3"}]}`: i PC gestiti dello
  **stesso account** del PC che chiede, lui compreso, in ordine di nome (senza distinguere maiuscole); `address` senza
  `/32`. Mai i PC di altri account né i peer messi a mano in `wg0.conf`. Un PC spostato di account
  (`…/sposta`) compare subito nell'elenco del nuovo account e sparisce da quello vecchio.
- Un indirizzo della VPN che non è di un PC gestito (un peer messo a mano, un indirizzo libero): `200 {"hosts":[]}`.
- Da fuori, e dal server stesso: `403` con l'errore solito più `vpnRequired`, come l'elenco:
  `{"error":"vpn_required","message":"I nomi dei PC si leggono solo dalla VPN.","currentEtag":null,"retryAfterSeconds":null,"vpnRequired":true}`.
- `503 vpn_disabled` se il server non gestisce WireGuard.
- Nessun limite di tentativi: è una sola lettura del database, e non dice niente a chi non è già nel tunnel con la
  chiave di un PC.

### VPN via HTTPS: `GET /v1/vpn/relay` (WebSocket, senza login; dalla 1.3)
Collegamento di riserva per le reti che bloccano WireGuard in UDP (protocollo «relay» versione 1): il client manda gli stessi
pacchetti WireGuard dentro un WebSocket (RFC 6455 su HTTP/1.1) verso lo stesso host e la stessa porta del server, per esempio
`wss://vpn.example.com:8443/v1/vpn/relay`.
- Il client chiede il sottoprotocollo `marshmellovpn-relay.1` (`Sec-WebSocket-Protocol`); il server lo conferma nella risposta 101.
- Un messaggio binario = un datagramma UDP di WireGuard, da 1 a 2048 byte (può arrivare in più frammenti), nei due sensi. Per
  ogni collegamento il server apre un socket UDP verso il WireGuard del server (`RDPM_VPN_RELAY_TARGET`, predefinito
  `127.0.0.1:51820`): ogni messaggio diventa un datagramma, ogni datagramma ricevuto un messaggio binario. Un messaggio vuoto
  si ignora; il client ignora i messaggi di testo.
- Il server chiude con `1009` un messaggio oltre 2048 byte, con `1003` un messaggio di testo, con `1000` dopo 120 s senza
  datagrammi in nessuna delle due direzioni (con il keepalive di 25 s di WireGuard non succede mentre il tunnel è vivo), con
  `1001` quando si spegne e con `1011` per un errore verso WireGuard. Ogni 20 s manda un frame di controllo WebSocket
  (keep-alive di ASP.NET Core: con .NET 8 è un Pong non richiesto, RFC 6455 §5.5.3, che il client non deve confermare).
- Nessun token: WireGuard autentica e cifra ogni pacchetto con le chiavi dei due lati, e il relay raggiunge solo la porta di
  WireGuard, che scarta tutto ciò che non è suo. Per lo stesso motivo il client può non controllare il certificato TLS.
- Errori prima dell'upgrade, in JSON come le altre rotte: `400 websocket_required` (richiesta che non è WebSocket),
  `400 relay_protocol` (manca il sottoprotocollo), `429 relay_busy` (già 64 collegamenti aperti in tutto o 8 dallo stesso
  indirizzo del cliente, quello dei limiti di accesso), `503 vpn_disabled` (VPN spenta sul server), `503 vpn_unavailable`
  (socket verso WireGuard non aperto). Un server più vecchio della 1.3 risponde `404`.
- Registro del server: una riga all'apertura e una alla chiusura (indirizzo, durata, motivo, byte inviati a WireGuard, byte
  ricevuti da WireGuard, rifiuti «porta chiusa» e byte verso il cliente), mai il contenuto dei pacchetti. Dalla 1.5, se
  WireGuard non ascolta su `RDPM_VPN_RELAY_TARGET` (ICMP «porta chiusa»), un avviso al primo rifiuto di ogni collegamento
  e uno all'avvio: il server, con la VPN accesa, manda un byte alla porta di WireGuard (che lo scarta) e guarda se torna
  il rifiuto.

### Plancia web dall'app: `POST /v1/web/link` (Bearer, dalla 1.5)
Serve ad aprire la plancia web `/vpn` nel browser con l'accesso già fatto, con l'account del token. Senza corpo;
`X-Device-Name` (facoltativa) è il nome del PC e finisce solo nel registro.
- `200 {"path":"/vpn/entra?c=<codice>","expiresInSeconds":60}`, con `Cache-Control: no-store`. Il codice è fatto di 32 byte
  casuali in base64url (43 caratteri) e vale 60 secondi, una volta sola. Il server lo tiene solo in memoria e solo come
  SHA-256: dopo un riavvio non vale più. Al massimo 5 codici validi per account: il sesto butta il più vecchio.
- Il percorso è relativo: l'app ci mette davanti l'indirizzo del server (dietro il proxy il server non sa il proprio nome
  pubblico) e lo apre nel browser di sistema. Il codice non va mai nel registro dell'app. Dalla 1.6 la plancia si apre
  solo dalla VPN: l'app chiede il codice all'indirizzo dell'account (la rotta è pubblica) e apre il percorso
  sull'indirizzo interno, `http://10.66.0.1:8787/vpn/entra?c=…`; con la VPN spenta il pulsante dell'app è spento.
- `401 unauthorized` senza token valido, come le altre rotte (vale il rinnovo del token su 401). Il cookie della plancia
  web non basta. Un server più vecchio della 1.5 risponde `404` o `405`: l'app apre `<server>/vpn`, la pagina di accesso.

`GET /vpn/entra?c=<codice>` la apre il browser, non l'app (dalla 1.6 solo dalla VPN: da fuori `403`, codice non usato):
- **codice valido:** crea la stessa sessione di un accesso con utente e password (cookie `rdpm_web`, HttpOnly,
  SameSite=Strict, Secure dietro HTTPS) e risponde `200` con una paginetta che va a `/vpn` da sola
  (`<meta http-equiv="refresh" content="0;url=/vpn">` e il link «Apri la plancia»). Niente `302`: con SameSite=Strict il
  cookie viaggia di sicuro solo se la navigazione verso `/vpn` parte dallo stesso sito;
- **codice sbagliato, scaduto o già usato** (o account eliminato nel frattempo): `400` con la pagina di accesso e il messaggio
  «Il collegamento è scaduto: accedi con utente e password, oppure riaprilo dall'app». Conta nel limite dei tentativi per
  indirizzo, lo stesso dell'accesso con la password; oltre il limite `429` con la pagina di accesso, anche con un codice
  giusto (che resta valido fino alla scadenza);
- tutte e due le risposte portano `Cache-Control: no-store` e `Referrer-Policy: no-referrer`;
- registro del server: una riga «Plancia web aperta dall'app» con utente, nome del PC e indirizzo; mai il codice.

La sessione è quella di sempre: chi non è amministratore vede, modifica ed elimina solo i PC del suo account (fino alla
1.5 vedeva anche gli altri, senza poterli toccare); gli amministratori (`RDPM_SYNC_WEB_ADMINS`) vedono tutti i PC, anche
quelli messi a mano, e fanno tutto il resto.

## 5. Cose volutamente non nella v1
- Documenti multipli per account, cronologia delle versioni.
- HTTPS: il server parla HTTP semplice; l'HTTPS per i PC senza VPN lo dà il proxy inverso del Synology (il contratto non cambia).
