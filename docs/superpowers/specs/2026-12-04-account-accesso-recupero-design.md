# Account: accesso, cambio utente, cambio password, password dimenticata

Data: 04/12/2026. Coinvolge tre parti: server `rdpm-sync` (questo repository, `server/rdpm-sync`), RdpManager per
Windows (questo repository, `src/RdpManager*`) e marshmelloVPN (repository `C:\Users\utente\Documents\marshmelloVPN`).

## Perché

Lo stesso account del server serve a RdpManager (connessioni sincronizzate) e a marshmelloVPN (PC della rete, file,
testi). Oggi si può entrare e uscire, ma non si può cambiare la password, e chi la dimentica non ha rimedio: l'unica
strada è cancellare l'account con la chiave di amministrazione. L'utente (amministratore di un piccolo gruppo di PC e
persone) vuole: accesso con l'account, cambio utente, recupero delle credenziali.

## Cosa c'è oggi (punti che il progetto deve rispettare)

- La password non lascia mai il PC dei programmi: dal nome utente e dalla password il client ricava (PBKDF2 → HKDF,
  `SyncCrypto.Derive`, uguale in RdpManager.Core e MarshmelloVpn.Core) un **segreto di accesso** (che va al server) e una
  **chiave di cifratura** (che resta sul PC). Il server conserva solo l'hash del segreto. Eccezione già esistente: il
  modulo di accesso della pagina web `/vpn` non ha JavaScript, manda la password (in HTTPS, o nel tunnel per
  `http://10.66.0.1:8787`) e il segreto lo ricava il server (`VpnWeb.cs`, `ClientKeys`).
- Il documento sincronizzato (tabella `documents`, uno per account, con versione/ETag) è
  `SyncCrypto.Seal(chiave, utente, RdpmFile.Export(elenco, password))`: è cifrato con la chiave **e** le password delle
  connessioni dentro sono cifrate con la password dell'account. Il server non lo può leggere.
- I client salvano password dell'account e token con DPAPI (`SyncState`); se il token scade o è revocato rifanno
  l'accesso da soli con la password salvata.
- **Rischio scoperto**: in `SyncService.RunAsync` di RdpManager, se il server non ha il documento (`Missing`) ma il PC ha
  già sincronizzato (`State.Base` non nullo), l'unione considera «cancellato dall'altra parte» tutto ciò che è nella base:
  le connessioni del PC verrebbero cancellate. Oggi non succede perché il documento non sparisce mai; con la
  reimpostazione della password sparirebbe.
- marshmelloVPN usa il proprio account (`account.sync`) o, se manca, quello di RdpManager in sola lettura
  (`VpnAccount.Resolve`). Non conosce il documento sincronizzato (non ha `RdpmFile` né l'unione).
- La pagina web del server (`/vpn`, `VpnWeb.cs`) ha già accesso con cookie, protezione CSRF e amministratori
  (`RDPM_SYNC_WEB_ADMINS`) che possono revocare dispositivi. È HTML senza JavaScript; su `http://10.66.0.1:8787` il
  browser non darebbe nemmeno WebCrypto.
- I client con la password salvata rifanno l'accesso da soli a ogni 401 (marshmelloVPN ogni 30 s, RdpManager ogni 5 min
  e nei tentativi ravvicinati). I limiti di tentativi (5 per IP+utente, 20 per utente in 15 min) bloccherebbero l'account
  in pochi minuti dopo un cambio di password, se i tentativi con la password vecchia contassero come errori.
- File e testi funzionano solo tra dispositivi dell'account del token (`VpnFiles.cs`); un dispositivo (chiave pubblica)
  appartiene a un solo account. La plancia vede comunque tutti i PC di tutti gli account.
- marshmelloVPN può avere un account automatico `pc-<nome>` con password casuale (creato dal file di configurazione con
  solo il codice di registrazione), salvato nello stesso `account.sync`: è l'unica copia di quella password.
- Linux ha già «Accedi», «Registrati», «Esci» (`RdpManager.Linux/Dialogs/AccountWindow.axaml`).
- Il tunnel VPN ha chiavi sue, legate al PC: password e account non lo toccano.

## Obiettivi

1. **Accesso** in marshmelloVPN: senza account, la plancia mostra al posto dell'elenco un riquadro con server, utente,
   password, «Accedi» e «Registrati» (codice di registrazione come in RdpManager). Con RdpManager e il suo account sul PC
   non si chiede niente (come oggi).
2. **Cambio utente** in marshmelloVPN (scelta dell'utente: **il PC passa al nuovo utente**): menu sul nome dell'account
   con «Cambia utente…» e «Cambia password…». Dopo il cambio il PC appartiene al nuovo account: file e testi di quell'utente
   arrivano qui e nella plancia il PC risulta suo. La VPN non si spegne e tiene indirizzo e chiave.
3. **Cambia password** (chi la ricorda), in RdpManager (dialogo «Account e sincronizzazione») e in marshmelloVPN.
4. **Password dimenticata, strada A**: l'amministratore la reimposta dalla pagina web del server; l'utente entra con una
   password provvisoria e il programma gli fa scegliere la sua.
5. **Nessuna perdita di connessioni** in nessun passaggio, anche con RdpManager vecchi sugli altri PC.

## Non obiettivi

- Codice di recupero personale (strada B) e link via email (strada C): esclusi ora; B si potrà aggiungere dopo.
- «Cambia password» e «Scegli la tua password» su Linux: valgono le correzioni del Core (niente cancellazioni, «password
  cambiata»); l'interfaccia si aggiunge dopo.
- «Esci» in marshmelloVPN senza un altro account: lascerebbe il PC senza nessuno che possa rinnovarne la registrazione
  (scelta di chi progetta; si cambia utente, non si resta senza).
- Gestione utenti completa sul web (creare, rinominare, disattivare): solo «Reimposta password».

## Anti-obiettivi (sarebbe un fallimento anche se funziona)

- Una password salvata o scritta nei log del server. (La provvisoria nasce sul server, resta solo in memoria il tempo di
  mostrarla all'amministratore e va cambiata al primo accesso: scelta presa perché la pagina web non ha JavaScript e
  dentro la VPN non avrebbe WebCrypto.)
- Connessioni cancellate su un PC dopo una reimpostazione o un cambio password.
- La VPN che si spegne o cambia indirizzo per un'operazione sull'account.
- Un amministratore che può leggere i dati cifrati di un utente.

## Strade considerate (scelta dell'utente: A, più 1-2-3)

- **A. Reimpostazione dall'amministratore** (scelta): password provvisoria creata e derivata nel browser
  dell'amministratore, comunicata a voce; si perde solo la copia sul server del documento, rifatta dal primo PC
  dell'utente che si collega. Semplice, nessuna infrastruttura nuova, adatta a un piccolo gruppo con un amministratore.
- **B. Codice di recupero personale**: niente amministratore e niente perdita, ma richiede una chiave dati casuale
  avvolta da password e codice (cambio del formato di cifratura). Rimandata.
- **C. Link via email**: richiede email negli account e un servizio di posta sul NAS; i dati cifrati si perderebbero
  comunque. Scartata.

## Come (deciso)

### Server `rdpm-sync`

- Colonne nuove in `accounts` (aggiunte con `ALTER TABLE` se mancano, come `last_seen_utc`):
  `must_change_password INTEGER NOT NULL DEFAULT 0`, `generation INTEGER NOT NULL DEFAULT 1`,
  `prev_hash BLOB`, `prev_salt BLOB`, `prev_iterations INTEGER` (l'hash del segreto precedente).
- **Generazione**: sale di 1 a ogni cambio e a ogni reimpostazione della password. `GET /v1/document` (anche 304) e
  `PUT` rispondono con `X-Rdpm-Generation`; anche il login la restituisce.
- `POST /v1/login`: nella risposta anche `mustChangePassword` e `generation`. I client vecchi li ignorano.
  Se il segreto è quello **precedente** (`prev_hash`): 401 con codice `password_changed` («La password dell'account è
  cambiata: accedi con quella nuova») e il tentativo **non conta** nei limiti (niente blocco per i PC rimasti indietro).
  Lo stesso per l'accesso del modulo web.
- **`POST /v1/account/password`** (token Bearer): corpo `{ currentSecret, newSecret, document?, documentEtag? }`
  (`document` in base64). In una sola transazione:
  - verifica `currentSecret` con gli stessi limiti di tentativi dell'accesso (401 `invalid_credentials`);
  - `newSecret` uguale al segreto attuale o a quello precedente → 400 `same_password` («Scegli una password diversa
    da quelle usate finora»): così un PC rimasto con la password vecchia non riesce mai a leggere un documento rifatto
    tenendo la sua base vecchia;
  - se l'account ha un documento della generazione attuale e `document` manca → 409 `document_required`;
  - se `document` c'è: deve valere `documentEtag` = versione attuale (409 `conflict` se no; se il documento non c'è o è
    di una generazione precedente, si accetta e sostituisce);
  - segreto attuale → `prev_*`, nuovo hash, `generation + 1`, `must_change_password = 0`, documento sostituito
    (versione + 1) se dato;
  - revoca tutti i token dell'account **tranne** quello della richiesta; risposta `{ etag, generation }`.
- **Reimposta password (pagina web, solo amministratori)**: in `/vpn` una sezione «Account» con l'elenco
  (`ListAccounts`) e per ciascuno «Reimposta password» (modulo con CSRF come la revoca, `POST /vpn/account/reimposta`).
  Il server genera una password provvisoria leggibile (`RandomNumberGenerator`, 4 gruppi di 4 caratteri senza
  ambigui), ne ricava il segreto come fa il modulo di accesso, e in una transazione: segreto attuale → `prev_*`, nuovo
  hash, `must_change_password = 1`, `generation + 1`, versione del documento + 1 (il contenuto resta: un PC con l'ETag
  vecchio non riceve 304 e vede la generazione nuova), revoca di tutti i token dell'account. Log: utente, amministratore,
  IP; mai la password. La pagina mostra la provvisoria una volta, con l'invito a comunicarla a voce. Non si reimposta il
  proprio account da lì (si usa «Cambia password»). Il documento rimasto è cifrato con la password di prima: un client
  vecchio non lo decifra («… Non ho cambiato niente»), quindi è sicuro.

- **`POST /v1/vpn/devices/{nome}/sposta`** (token Bearer del **nuovo** account): corpo `{ fromUsername, fromSecret }`.
  Verifica le credenziali del vecchio account con i limiti dell'accesso; il dispositivo `{nome}` deve essere del vecchio
  account; nel nuovo non deve esserci già un dispositivo con lo stesso nome (409 `name_taken`); sposta `account_id`
  (chiave, indirizzo e peer WireGuard restano uguali: nessun riavvio del tunnel). I trasferimenti in sospeso verso quel
  PC restano del vecchio account e scadono da soli. Log: dispositivo, da, a, IP.

### RdpManager (Core + Windows)

- `SyncHttp`: `ChangePasswordAsync`, lettura di `mustChangePassword`/`generation` dal login e di `X-Rdpm-Generation`.
- `SyncState.Generation` (null = sconosciuta, file vecchi): salvata a ogni sincronizzazione riuscita.
- `SyncService.RunAsync`:
  - documento `Missing` → si unisce come alla prima sincronizzazione (base vuota: niente cancellazioni), sempre;
  - generazione del server diversa da quella salvata (o salvata sconosciuta dopo un cambio) → base vuota (unione, niente
    cancellazioni); se in più il documento non si decifra → si tratta come `Missing` e il `PUT` (con il suo ETag) lo
    sostituisce. Con la stessa generazione un documento illeggibile resta com'è oggi («Non ho cambiato niente»).
  - 401 `password_changed` → niente più riaccessi automatici con la password salvata; `AuthFailed` con il testo «La
    password dell'account è cambiata: esci e accedi con quella nuova».
- `SyncService.ChangePasswordAsync(attuale, nuova)`: verifica che `attuale` sia quella salvata; sincronizza; costruisce il
  documento dall'elenco unito con chiave e password nuove; chiama l'endpoint con l'ETag; su `conflict` risincronizza e
  riprova (al massimo 3 volte); aggiorna `SyncState` (password nuova, `Etag`, `Base`). Il token resta valido.
- `SignInAsync` restituisce anche `MustChangePassword`; il dialogo, dopo l'accesso, apre subito «Scegli la tua password»
  (password provvisoria come «attuale», già nota). Se l'utente annulla resta dentro, con una riga gialla che lo ricorda.
- Dialogo «Account e sincronizzazione»: pulsante «Cambia password…» (con account). Dialogo nuovo: password attuale, nuova,
  ripeti, regole minime uguali alla registrazione, messaggi chiari.
- Versione 1.23.0.

### marshmelloVPN

- `MarshmelloVpn.Core`: `SyncHttp`/`SyncService` con `ChangePasswordAsync` **senza documento** (marshmelloVPN non lo sa
  rifare) e `mustChangePassword` dal login. Con 409 `document_required` il testo è: «Questo account ha le connessioni di
  RdpManager: cambia la password da RdpManager (Account e sincronizzazione), così si cifrano di nuovo anche quelle.»
  Dopo una reimpostazione il documento è di una generazione precedente, quindi la provvisoria si cambia anche da qui.
- 401 `password_changed` → l'icona smette di riprovare, un fumetto una volta sola e la plancia mostra il riquadro di
  accesso («La password è cambiata: accedi con quella nuova»).
- Con l'account di RdpManager (`VpnAccountSource.RdpManager`) «Cambia password…» rimanda a RdpManager (file in sola
  lettura).
- Plancia: riquadro di accesso al posto dell'elenco senza account; menu sul nome dell'account (vedi Obiettivo 2);
  «Registrati…» (utente, password, ripeti, codice) che dopo la registrazione fa l'accesso.
- **«Cambia utente…»**: utente e password del nuovo account (o «Registrati…»). Passi: accesso al nuovo account; se questo
  PC è un dispositivo dell'account in uso (vecchio), lo sposta con l'endpoint qui sotto usando il segreto del vecchio
  account (che il programma ha già: il proprio `account.sync` o quello di RdpManager, entrambi leggibili con DPAPI);
  solo se lo spostamento riesce, il nuovo account diventa quello di marshmelloVPN. La copia delle credenziali del vecchio
  account resta in `account-precedente.sync` (mai usata da sola; serve a non perdere la password casuale di un account
  automatico `pc-<nome>`). Se lo spostamento fallisce non cambia niente e lo si dice.
- Dopo un accesso con `mustChangePassword` si apre «Scegli la tua password».
- Versione 2.3.0.

## Lasciato a chi costruisce

- Testi esatti, impaginazione dei dialoghi e della sezione web (stile delle pagine esistenti).
- Forma della password provvisoria (purché ≥ 12 caratteri casuali e facile da dettare).
- Dove mettere il codice condiviso tra i due dialoghi di marshmelloVPN.
- Ordine di rilascio: prima il server (compatibile coi client vecchi), poi RdpManager 1.23.0, poi marshmelloVPN 2.3.0.
- Verificare che RdpManager, quando il PC non è più un dispositivo del suo account, non provi a registrarlo di nuovo
  (il tunnel ormai lo gestisce marshmelloVPN); se lo fa, va impedito.

## Verifiche

- Prove automatiche: endpoint (verifica segreto, `document_required`, `conflict`, revoca degli altri token, reimposta con
  `stale`, intestazione), unione con documento `Missing`/`stale` senza cancellazioni (la prova deve fallire col codice di
  oggi), cambio password con conflitto e riprova, primo accesso con `mustChangePassword`, interfacce che si disegnano.
- Prova vera sul server di casa con un account di prova creato e poi cancellato: reimposta dal web, accesso con la
  provvisoria da RdpManager e da marshmelloVPN, cambio password, cambio utente con spostamento del PC, connessioni
  intatte, VPN mai spenta.
