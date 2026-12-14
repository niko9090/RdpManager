# File fra i PC: senza limite di grandezza, a pezzi in parallelo, con pausa e ripresa

Data: 14/12/2026. Riguarda rdpm-sync (server), marshmelloVPN per Windows e Android, RdpManager per Windows e Linux.

## Perché

Oggi un file passa dal server in una sola richiesta, al massimo 100 MB (`RDPM_SYNC_MAX_FILE_MB`, fino a 2048). Se la
rete cade si ricomincia da capo, e non si può mettere in pausa. L'utente vuole:

- **nessun limite di grandezza** («devo poter mandare ciò che voglio»);
- **pausa e ripresa** dell'invio e della ricezione;
- **trasferimento a pezzi in parallelo**, come JDownloader, per andare più veloce.

Il percorso resta quello di oggi: chi invia carica sul server, chi riceve scarica dal server. Funziona anche se il
destinatario è spento, e passa dove passa la plancia.

## Limiti che restano

- **Spazio sul disco del server.** È un limite fisico, non scelto: un file si accetta se ci sta, lasciando 1 GB libero.
  Se non ci sta, l'errore è 507 `server_full`, con un messaggio che dice quanto spazio c'è: «Sul server ci sono 12,3 GB
  liberi: il file ne occupa 20,0».
- `RDPM_SYNC_MAX_FILE_MB` non esiste più. Se è impostata, viene ignorata con una riga nel registro all'avvio.
- Restano come oggi: i giorni di conservazione dei file non ritirati (`RDPM_SYNC_FILE_DAYS`) e il numero massimo di file
  in attesa per account (`RDPM_SYNC_MAX_PENDING_FILES`), che conta anche i caricamenti non finiti.

## Server (rdpm-sync 1.4.0)

Tutte le rotte usano lo stesso token e l'intestazione `X-Device-Name` di oggi. Le rotte vecchie restano per le app
vecchie: `POST /v1/vpn/files`, `/accept`, `/reject`. Anche loro perdono il limite di grandezza e prendono il controllo
dello spazio libero.

**Stati di un trasferimento:**
- `uploading`: in caricamento, il destinatario non lo vede;
- `ready`: pronto, il destinatario lo vede in `GET /v1/vpn/files` come oggi.

Il file parziale sta su disco come `<id>.part`, quello pronto come `<id>.bin`. I pezzi ricevuti si ricordano nel
database: o una tabella `transfer_parts(id, idx)`, o un campo a bit. Sopravvivono a un riavvio del server.

**Rotte:**
1. `POST /v1/vpn/files/uploads`, corpo `{ "to": "<PC>", "name": "<file>", "size": <byte> }`.
   - Controlla destinatario, nome, file in attesa e spazio.
   - Crea il trasferimento in `uploading` e risponde 201 con `{ "id", "partSize": 8388608, "parts": <numero> }`.
   - `size` può essere 0: il file vuoto è valido, ha 0 pezzi e si completa subito.
2. `PUT /v1/vpn/files/uploads/{id}/parts/{n}`, con il corpo che contiene i byte del pezzo n.
   - Il pezzo n parte da n × partSize ed è lungo partSize. L'ultimo è più corto.
   - L'intestazione `X-Part-Sha256` (esadecimale) è obbligatoria: se non corrisponde, risposta 422 `part_corrupt` e il
     pezzo non conta.
   - Lunghezza sbagliata: 400 `part_size`.
   - Ripetere un pezzo è lecito: lo sovrascrive.
   - Pezzi diversi possono arrivare insieme: il server scrive ognuno al suo posto, senza lucchetto globale sul file.
   - Risponde 204.
3. `GET /v1/vpn/files/uploads/{id}`: dice a chi invia cosa ha il server, per riprendere: `{ "id", "to", "name", "size",
   "partSize", "received": [0,1,2,5,…] }`.
4. `POST /v1/vpn/files/uploads/{id}/complete`.
   - Se mancano pezzi: 409 `parts_missing` con l'elenco.
   - Altrimenti il file diventa `<id>.bin`, lo stato passa a `ready` e la risposta è uguale a quella del POST vecchio (201).
5. `DELETE /v1/vpn/files/uploads/{id}`: chi invia annulla. Si cancellano il file e la riga.
6. `GET /v1/vpn/files/uploads`: i caricamenti non finiti di questo PC, per riprenderli dopo un riavvio dell'app.
7. `GET /v1/vpn/files/{id}/content`: chi riceve scarica il file pronto.
   - Accetta le richieste `Range: bytes=a-b`, con risposte 206 e `Content-Range`. Così si scarica a pezzi in parallelo e
     si riprende da dove si era rimasti.
   - Non cancella niente.
   - Intestazioni `X-File-Name` (come oggi) e `X-File-Sha256` (l'impronta di tutto il file). L'impronta si calcola una
     volta, al `complete`, e si salva.
8. `POST /v1/vpn/files/{id}/done`: chi riceve conferma di avere tutto. Si cancellano file e riga. `/reject` resta per
   rifiutare.

**Altre regole del server:**
- I limiti di Kestrel sul corpo: niente limite per `POST /v1/vpn/files`, che è la rotta vecchia; per i pezzi basta
  partSize più un margine. Il limite dei documenti resta.
- Un caricamento non toccato da `RDPM_SYNC_FILE_DAYS` giorni si cancella, come i file pronti non ritirati.
- Nel registro: una riga quando il caricamento inizia, una quando finisce o viene annullato. Mai una riga per pezzo.

## App: invio

Il file si divide in pezzi da partSize. Se ne mandano **4 alla volta** (con una scelta da 1 a 8 nelle impostazioni,
dove le app ne hanno); ogni pezzo ha il suo SHA-256.

- **Pausa:** smette di mandare pezzi nuovi e interrompe quelli in viaggio. Lo stato si salva sul disco locale: percorso
  del file, grandezza, data di modifica e id sul server.
- **Riprendi:** chiede `GET /uploads/{id}` e manda solo i pezzi che mancano.
- **Riavvio dell'app o del PC:** si riprende da solo con «Riprendi», o resta in pausa se l'utente l'aveva messa.
- Se il file sul disco è cambiato (grandezza o data diverse), non si riprende: si annulla e lo si dice.
- **Errori:**
  - rete o 5xx: riprova automatica del pezzo, con attese crescenti fino a 1 minuto, senza fine finché l'utente non
    mette in pausa o annulla;
  - 404 sul caricamento: il server l'ha scaduto; si ricomincia da capo, una volta sola, dicendolo.
- **Annulla:** fa `DELETE`.
- **Fine:** `complete`, poi il messaggio di oggi «inviato a …».

## App: ricezione

Oggi un file pronto si scarica e si salva da solo. Resta così, ma:
- a pezzi in parallelo: 4 alla volta, con `Range` su `/content`, scritti al loro posto in un file `<nome>.part` nella
  cartella di arrivo;
- con pausa e ripresa: lo stato dei pezzi ricevuti si salva accanto, e alla ripresa si scaricano solo i mancanti;
- alla fine si confronta lo SHA-256 con `X-File-Sha256`:
  - se è uguale: si rinomina il file nel nome vero, con le regole di oggi per i doppioni, e si chiama `done`;
  - se è diverso: si riscaricano tutti i pezzi, una volta; se è ancora diverso, si dice «File arrivato rovinato» e non si
    chiama `done`.

## App: cosa si vede

Un elenco «Trasferimenti», nella finestra dei file o nella plancia, dove l'app ha già lo scambio di file. Per ognuno:
- nome, verso chi o da chi;
- barra di avanzamento, velocità e tempo che manca;
- pulsanti **Pausa**, **Riprendi** e **Annulla**.

Al termine il trasferimento sparisce dall'elenco con il messaggio di oggi.

## Server vecchio

Se `POST /v1/vpn/files/uploads` risponde 404 o 405, l'app usa la rotta vecchia: un'unica richiesta, senza pausa né
pezzi, come oggi. Se `/content` risponde 404, usa `/accept`.

## Fuori da questo lavoro

- Il trasferimento diretto fra due PC accesi, senza passare dal server.
- Scaricare mentre l'altro sta ancora caricando.
- Le cartelle intere: si mandano come file singoli, come oggi.

## Dettagli del server 1.4.0, per le app

Aggiunti dopo che il server è stato scritto; il codice è in `server/rdpm-sync/VpnFiles.cs`.

**Codici di errore:**
- `400 invalid_part`, `400 part_sha_missing`, `400 part_size`;
- `422 part_corrupt`;
- `404 upload_not_found`: il caricamento non c'è più (scaduto o annullato, anche un pezzo arrivato dopo il `DELETE`) o
  è di un altro PC; si ricomincia una volta;
- `409 upload_closed`: il caricamento è già completo (un pezzo arrivato dopo `complete`, o un `DELETE` di un file già
  pronto);
- `409 parts_missing`: risposta di `complete` con l'elenco dei pezzi che mancano;
- `507 server_full`.

Una rotta sconosciuta a un server vecchio risponde 404 senza corpo JSON, o 405.

**Comportamento:**
- **Proprietario:** il caricamento è del PC che lo ha cominciato. Gli altri PC, anche dello stesso account, ricevono 404.
- **`complete`:**
  - legge tutto il file per calcolare lo SHA-256: per file da decine di GB servono minuti. Le app devono dargli un tempo
    lungo, almeno 30 minuti, e se la connessione cade richiamarlo: un `complete` ripetuto aspetta il primo e
    risponde 201;
  - un `complete` su un file già pronto risponde di nuovo 201.
- **`DELETE` di un file già pronto:** 409, perché ormai solo il destinatario può rifiutarlo.
- **`GET /v1/vpn/files/uploads/{id}`** (e ogni voce di `GET /v1/vpn/files/uploads`) porta anche `parts`, `state`
  (`uploading` o `ready`) e `createdUtc`. Per un file già pronto `received` elenca tutti i pezzi: un'app che riprende
  dopo un `complete` andato a buon fine chiama di nuovo `complete` e riceve 201.
- **Range fuori dal file:** 416 con `Content-Range: bytes */<grandezza>`. Più intervalli in una richiesta non si
  usano: il server manda tutto il file con 200.
- **Pezzo interrotto** (pausa): non conta; alla ripresa `received` non lo elenca e si rimanda.
- **`X-File-Sha256`:** manca nei file arrivati sul server prima della 1.4.0. In quel caso l'app salta il confronto e
  non dice «rovinato».
- **Spazio:** il controllo dello spazio conta anche i byte che i caricamenti non finiti devono ancora scrivere.
