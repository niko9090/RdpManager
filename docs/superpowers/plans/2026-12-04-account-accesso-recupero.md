# Account: accesso, cambio utente, cambio password, password dimenticata — piano di lavoro

> **Per chi esegue (agenti):** skill da usare: superpowers:subagent-driven-development (consigliata) oppure
> superpowers:executing-plans, un compito alla volta. I passi hanno le caselle (`- [ ]`) per segnare l'avanzamento.

**Obiettivo:** cambio password, password provvisoria dall'amministratore e cambio utente che sposta il PC, senza mai perdere
connessioni né spegnere la VPN.

**Architettura:** il server tiene una **generazione** per account (sale a ogni cambio o reimpostazione) e l'hash del
segreto precedente. I client usano la generazione per unire senza cancellare quando il documento sparisce o cambia
password. marshmelloVPN non tocca mai il documento: cambia password senza documento e sposta il PC tra account con un
endpoint nuovo.

**Tecnologie:** .NET 8, ASP.NET Core minimal API + SQLite (server `rdpm-sync`), WinForms (RdpManager, marshmelloVPN), xUnit.

**Progetto:** `docs/superpowers/specs/2026-12-04-account-accesso-recupero-design.md` (leggerlo prima: questo piano non
ripete il perché).

## Vincoli per tutti i compiti

- La password non lascia il PC, salvo la provvisoria che nasce sul server e il modulo web (come oggi). Mai password né
  segreti nei log del server.
- Tutti i testi per l'utente in italiano, stile delle finestre e pagine esistenti. Nomi delle prove in italiano
  (`Il_cambio_password_...`), come nel resto del repository.
- Ordine di rilascio: server (compatibile con i client vecchi) → RdpManager 1.23.0 → marshmelloVPN 2.3.0.
- Server: versione `SyncApp.Version` da `"1.1.0"` a `"1.2.0"`. Pubblicazione: `pwsh server/deploy-synology.ps1`.
- RdpManager: `powershell -File scripts/release.ps1 -Version 1.23.0` (vuole l'albero pulito: prima il commit).
  marshmelloVPN: `scripts/release.ps1` del suo repository, versione 2.3.0.
- Codici di errore nuovi (JSON `{ error, message }` come gli altri): `password_changed` (401), `same_password` (400),
  `document_required` (409), `name_taken` (409), `same_account` (400). Intestazione nuova: `X-Rdpm-Generation`.
- Testi fissati dal progetto: «La password dell'account è cambiata: accedi con quella nuova» (server, 401
  `password_changed`); «La password dell'account è cambiata: esci e accedi con quella nuova» (RdpManager); «Scegli una
  password diversa da quelle usate finora» (`same_password`); «Questo account ha le connessioni di RdpManager: cambia la
  password da RdpManager (Account e sincronizzazione), così si cifrano di nuovo anche quelle.» (marshmelloVPN con 409
  `document_required`).
- Commit con le righe finali `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>` e
  `Claude-Session: https://claude.ai/code/session_011Y5bRVgrBWjVrkr8c3Q5mM`.
- Dopo ogni prova o compilazione si cancellano subito `dist/`, `artifacts/` e i file di prova (disco C quasi pieno).

## Punti da guardare in revisione

1. **PC rimasti con la password vecchia** (RdpManager ≤ 1.22 che riprova ogni 5 minuti, marshmelloVPN ogni 30 s): l'account
   non deve bloccarsi mai. Prova nel Compito 2: 40 accessi col segreto vecchio → sempre 401 `password_changed`, mai 429,
   e subito dopo l'accesso col segreto nuovo riesce.
2. **Reimpostazione mentre un altro PC ha modifiche non sincronizzate**: dopo l'accesso con la password nuova quel PC
   unisce (base vuota) e non cancella niente, né da sé né dal server. Prova nel Compito 5 (fallisce col codice di oggi).
3. **Password provvisoria dettata a voce**: niente caratteri ambigui, solo minuscole e cifre, gruppi separati da `-`.
   Prova nel Compito 3: forma `^[a-hjkmnp-z2-9]{4}(-[a-hjkmnp-z2-9]{4}){3}$`, 200 generate tutte diverse.
4. **Cambio utente con nome già preso nel nuovo account**: 409 `name_taken`, e su marshmelloVPN non cambia niente
   (`account.sync` intatto, PC ancora del vecchio account). Prove nei Compiti 2 e 8.
5. **Cambio password mentre un altro PC salva il documento**: conflitto → risincronizza e riprova (al massimo 3), nessuna
   connessione persa. Prova nel Compito 6 con `BeforePutForTests`.

---

## Parte 1 — Server `rdpm-sync` (`server/rdpm-sync`, prove in `server/rdpm-sync.Tests`)

### Compito 1: archivio — generazione, segreto precedente, documento della generazione

**File:**
- Modifica: `server/rdpm-sync/Store.cs` (schema righe ~43-80, `Account`, `DocumentInfo`, `CreateAccount`, `FindAccount`,
  `GetDocument`, `PutDocument`)
- Prova: `server/rdpm-sync.Tests/AccountStoreTests.cs` (nuovo)

**Interfacce:**
- Produce:
  - `Account(long Id, string Username, byte[] Hash, byte[] Salt, int Iterations, bool Disabled, bool MustChangePassword = false, long Generation = 1, byte[]? PrevHash = null, byte[]? PrevSalt = null, int? PrevIterations = null)`
  - `DocumentInfo(long Version, byte[] Blob, DateTimeOffset UpdatedUtc, long Generation = 1)`: generazione dell'account
    quando il documento è stato scritto.
  - `enum PasswordChangeResult { Ok, Conflict, DocumentRequired }`
  - `PasswordChangeResult ChangePassword(long accountId, string newSecret, int iterations, byte[]? document, long? expectedVersion, long keepTokenId, out long generation, out long? documentVersion)`
  - `bool ResetPassword(long accountId, string newSecret, int iterations, out long generation)`
  - `bool MoveDevice(long deviceId, long toAccountId)`

Scelta di chi scrive il piano (il progetto non la nomina): colonna `documents.generation INTEGER NOT NULL DEFAULT 1`,
serve a distinguere «documento della generazione attuale» da «di una precedente». Le colonne nuove di `accounts` sono quelle
del progetto (`must_change_password`, `generation`, `prev_hash`, `prev_salt`, `prev_iterations`). Si aggiungono con
`ALTER TABLE` se mancano, come `last_seen_utc`.

- [ ] **Passo 1: prove che falliscono** in `AccountStoreTests`:
  - `Un_database_vecchio_prende_le_colonne_nuove`: database creato con lo schema di oggi; si riapre con `Store` e
    `FindAccount("mario")!.Generation == 1`, `MustChangePassword == false`.
  - `Il_cambio_password_sposta_il_segreto_e_alza_la_generazione`:
    - `PrevHash` = hash di prima, generazione 2, `must_change_password` 0;
    - il token `keepTokenId` resta valido, gli altri revocati.
  - `Senza_documento_nuovo_un_documento_della_generazione_attuale_lo_impedisce`: `DocumentRequired`; con documento e
    `expectedVersion` sbagliata `Conflict`; con quella giusta `Ok` e `documentVersion` = versione + 1, `Generation` del
    documento = generazione nuova.
  - `Un_documento_di_una_generazione_vecchia_non_serve`: dopo `ResetPassword`, `ChangePassword(..., document: null, ...)`
    → `Ok` e il documento resta (generazione vecchia).
  - `La_reimpostazione_alza_versione_e_generazione_e_revoca_tutto`:
    - versione del documento + 1 con lo stesso contenuto;
    - `MustChangePassword`;
    - nessun token valido.
  - `PutDocument_scrive_la_generazione_attuale`.
  - `MoveDevice_cambia_solo_l_account` (stessa chiave e stesso indirizzo).
- [ ] **Passo 2:** `dotnet test server/rdpm-sync.Tests --filter "FullyQualifiedName~AccountStoreTests"` → non compila
  / fallisce.
- [ ] **Passo 3:** realizzare in `Store.cs`. Ogni metodo è una sola transazione SQLite. `ResetPassword` e
  `ChangePassword` copiano hash, sale e iterazioni attuali in `prev_*`.
- [ ] **Passo 4:** stesso comando → tutte superate; poi `dotnet test server/rdpm-sync.Tests` → tutte superate.
- [ ] **Passo 5:** commit «Server: generazione dell'account e segreto precedente nell'archivio».

### Compito 2: API — accesso, documento, cambio password, sposta PC

**File:**
- Modifica: `server/rdpm-sync/SyncApp.cs` (`CheckCredentials` ~134, `/v1/login` 168, `/v1/document` 222-280,
  `Version` 14)
- Modifica: `server/rdpm-sync/VpnEndpoints.cs` (accanto a `/rename`, riga ~223)
- Modifica: `docs/sync-server-api.md`
- Prova: `server/rdpm-sync.Tests/AccountPasswordTests.cs` (nuovo; aiuti come `VpnRenameTests`: `TestServer`,
  `CreateAccountAsync`, `LoginAsync`, `TestServer.Secret`)

**Interfacce:**
- Consuma: Compito 1.
- Produce (contratto HTTP usato dai Compiti 4 e 7):
  - `POST /v1/login` → `{ token, tokenType, expiresUtc, username, mustChangePassword: bool, generation: long }`.
    Segreto = quello precedente → 401 `password_changed`, che **non** chiama `Fail` sui limitatori. Vale anche per il
    modulo web, perché passa da `CheckCredentials`.
  - `GET /v1/document` (anche 304 e 404) e `PUT` → intestazione `X-Rdpm-Generation: <generazione dell'account>`.
  - `POST /v1/account/password` (Bearer) con corpo `{ currentSecret, newSecret, document?: base64, documentEtag?: "\"vN\"" }`
    → 200 `{ etag: string|null, generation }`. Errori:
    - 401 `invalid_credentials`, con i limiti dell'accesso (si verifica con `CheckCredentials(ctx, t.Username, currentSecret)`);
    - 400 `same_password`, se il nuovo segreto è uguale a quello attuale o al precedente;
    - 409 `document_required`;
    - 409 `conflict`, con `currentEtag`.
  - `POST /v1/vpn/devices/{nome}/sposta` (Bearer del nuovo account) con corpo `{ fromUsername, fromSecret }` → 200
    `{ name, address }`. Errori:
    - 401 dalle credenziali del vecchio account (con i limiti);
    - 404 `not_found`, se `{nome}` non è un dispositivo del vecchio account;
    - 409 `name_taken`;
    - 400 `same_account`.
    Log: «Dispositivo spostato: {Name} da {From} a {To} da {Ip}».

- [ ] **Passo 1: prove che falliscono** in `AccountPasswordTests`:
  - `Il_login_dice_generazione_e_se_va_cambiata_la_password`;
  - `Il_segreto_vecchio_dice_password_changed_e_non_blocca_l_account`:
    - cambio password;
    - 40 login col segreto vecchio → tutti 401 `password_changed`;
    - poi il login col nuovo segreto → 200 (Punto 1).
  - `Cambia_password`:
    - con segreto attuale sbagliato → 401;
    - con nuovo uguale al vecchio → 400 `same_password`;
    - a cambio fatto, il token della richiesta funziona ancora e un altro token dello stesso account → 401.
  - `Con_documento_della_generazione_attuale_serve_il_documento_nuovo` (409 `document_required`, poi 409 `conflict` con
    ETag vecchio, poi 200 con quello giusto e GET restituisce il blob nuovo);
  - `Il_documento_porta_la_generazione_nell_intestazione` (GET 200, 304, 404 e PUT);
  - `Sposta`:
    - il dispositivo passa al nuovo account con lo stesso indirizzo (GET `/v1/vpn/devices`, `owner` nuovo);
    - con un nome già presente nel nuovo account → 409 `name_taken` e il dispositivo resta dov'era;
    - con il segreto vecchio sbagliato → 401;
    - con lo stesso account → 400 `same_account`.
- [ ] **Passo 2:** `dotnet test server/rdpm-sync.Tests --filter "FullyQualifiedName~AccountPasswordTests"` → fallisce.
- [ ] **Passo 3:** realizzare. Lo spostamento non tocca i peer WireGuard (stessa chiave). Se `VpnEndpoints` tiene dati
  per account in memoria (vedi `ForgetAccountAsync`), aggiornarli. Documentare i due endpoint e i campi nuovi in
  `docs/sync-server-api.md`.
- [ ] **Passo 4:** prima stesso filtro, poi tutto `server/rdpm-sync.Tests`; tutte superate.
- [ ] **Passo 5:** commit «Server: cambio password, segreto precedente senza blocchi, spostamento del PC tra account».

### Compito 3: pagina web — «Reimposta password» per gli amministratori

**File:**
- Modifica: `server/rdpm-sync/VpnWeb.cs` (`Map` riga 30, `Dashboard` 105)
- Prova: `server/rdpm-sync.Tests/VpnWebTests.cs` (aggiungere), `server/rdpm-sync.Tests/AccountPasswordTests.cs`
  (generatore)

**Interfacce:**
- Consuma: `Store.ResetPassword`, `Store.ListAccounts`, `ClientKeys.AuthSecret(user, pw, options.WebKdfIterations)`.
- Produce:
  - `public static string TemporaryPassword.New()` in `server/rdpm-sync/TemporaryPassword.cs` (nuovo): 4 gruppi di 4
    caratteri tra `abcdefghjkmnpqrstuvwxyz23456789`, separati da `-`, con `RandomNumberGenerator`;
  - `POST /vpn/account/reimposta` (modulo: `csrf`, `utente`).

- [ ] **Passo 1: prove che falliscono:**
  - `La_password_provvisoria_si_detta_facilmente` (forma del Punto 3; 200 diverse);
  - `Solo_un_amministratore_vede_e_usa_Reimposta`:
    - per un non amministratore niente sezione «Account»;
    - il suo POST dà 403 e la password non cambia.
  - `La_reimpostazione_mostra_la_provvisoria_una_volta_e_funziona`:
    - la pagina di risposta contiene la provvisoria;
    - `/v1/login` con `TestServer.Secret(utente, provvisoria)` → 200 con `mustChangePassword: true`;
    - il vecchio token → 401;
    - il registro del server non contiene la provvisoria (usare il logger in memoria di `TestServer`, se c'è; altrimenti
      aggiungerlo).
  - `Il_proprio_account_non_si_reimposta_dal_web` (messaggio che rimanda a «Cambia password»);
  - `Senza_csrf_non_si_reimposta`.
- [ ] **Passo 2:** `dotnet test server/rdpm-sync.Tests --filter "FullyQualifiedName~VpnWebTests|FullyQualifiedName~AccountPasswordTests"`
  → fallisce.
- [ ] **Passo 3:** realizzare. Sezione «Account» sotto i dispositivi: tabella utente, creato, documento sì/no, pulsante con
  `confirm('Reimpostare la password di …?')`. Dopo il POST, pagina con la provvisoria in grande e «Comunicala a voce: al
  primo accesso il programma chiede di sceglierne una nuova. Non la vedrai più». Niente redirect, così non finisce
  nell'URL. Log: «Password reimpostata: utente {User} da {Admin} ({Ip})».
- [ ] **Passo 4:** tutto `server/rdpm-sync.Tests` superato.
- [ ] **Passo 5:** commit «Server: reimposta password dalla pagina web (amministratori)». Poi
  `pwsh server/deploy-synology.ps1` (lento, in background) e verifiche dal PC:
  - `/health` → `"version":"1.2.0"`;
  - `POST /v1/account/password` senza token → 401;
  - `POST /v1/vpn/devices/x/sposta` senza token → 401.

---

## Parte 2 — RdpManager 1.23.0 (`src/RdpManager.Core`, `src/RdpManager`, prove in `tests/RdpManager.Tests`)

### Compito 4: client HTTP e stato — generazione, `mustChangePassword`, `password_changed`

**File:**
- Modifica: `src/RdpManager.Core/SyncHttp.cs` (`LoginAsync` 195, `GetDocumentAsync` 216, `PutDocumentAsync` 237)
- Modifica: `src/RdpManager.Core/SyncService.cs` (`SyncState` righe 13-60)
- Prova: `tests/RdpManager.Tests/SyncAccountTests.cs` (nuovo, stessa impalcatura di `SyncClientServerTests`: server vero
  in memoria; impostare anche `WebKdfIterations = 1000`)

**Interfacce:**
- Produce:
  - `public sealed record LoginResult(string Token, bool MustChangePassword, long? Generation)`;
    `Task<LoginResult> SyncHttp.LoginAsync(...)` (i chiamanti di oggi usano `.Token`).
  - `RemoteDocument(RemoteDocumentKind Kind, byte[]? Blob, string? Etag, long? Generation = null)`;
    `PutOutcome(bool Conflict, string? Etag, long? Generation = null)`.
  - `public sealed record PasswordChanged(string? Etag, long Generation)`;
    `Task<PasswordChanged> SyncHttp.ChangePasswordAsync(string token, string currentSecret, string newSecret, byte[]? document, string? documentEtag, CancellationToken ct = default)`.
  - `long? SyncState.Generation` (si salva; `null` per i file vecchi); `bool SyncState.MustChangePassword`.

- [ ] **Passo 1: prove che falliscono:**
  - `Il_login_porta_generazione_e_obbligo_di_cambio`;
  - `Il_documento_porta_la_generazione`;
  - `ChangePasswordAsync_porta_gli_errori_del_server` (`SyncServerException.Code` = `same_password`,
    `document_required`, `conflict`);
  - `Lo_stato_vecchio_senza_generazione_si_legge` (JSON di oggi → `Generation == null`).
- [ ] **Passo 2:** `dotnet test tests/RdpManager.Tests --filter "FullyQualifiedName~SyncAccountTests"` → fallisce.
- [ ] **Passo 3:** realizzare; adattare i chiamanti di `LoginAsync` (`SyncService`).
- [ ] **Passo 4:** stesso filtro superato e `dotnet build RdpManager.sln` senza errori (anche `RdpManager.Linux`).
- [ ] **Passo 5:** commit.

### Compito 5: sincronizzazione che non cancella — documento sparito, generazione nuova, password cambiata

**File:**
- Modifica: `src/RdpManager.Core/SyncService.cs` (`RunAsync` ~548-650, `SyncAsync` ~505, `WithTokenAsync` ~342,
  `LoginAsync` privato ~540)
- Prova: `tests/RdpManager.Tests/SyncAccountTests.cs`

**Interfacce:**
- Consuma: Compito 4.
- Produce: niente di nuovo all'esterno. `SyncOutcome` con `SyncStatus.AuthFailed` e il messaggio «La password
  dell'account è cambiata: esci e accedi con quella nuova» quando il server dice `password_changed`.

Regole (dal progetto):
1. `Missing` → base vuota, sempre.
2. Generazione del server ≠ `State.Generation`, oppure `State.Generation == null` dopo un cambio, → base vuota. Se in più
   il documento non si decifra → come `Missing`, ma il `PUT` va con `If-Match` dell'ETag letto.
3. Stessa generazione e documento illeggibile → come oggi («… Non ho cambiato niente»).
4. 401 `password_changed` → nessun nuovo accesso automatico finché l'utente non rifà l'accesso. Serve un campo in memoria
   e in `SyncState` (`PasswordChanged`), azzerato da `SignInAsync`. Vale anche in `WithTokenAsync`.
5. A sincronizzazione riuscita si salva `State.Generation`.

- [ ] **Passo 1: prove che falliscono** (le prime due **devono fallire col codice di oggi**: eseguirle prima di toccare
  `RunAsync` e annotare l'errore):
  - `Documento_sparito_dal_server_non_cancella_le_connessioni`: PC sincronizzato con 3 connessioni; si cancella il
    documento direttamente nel database del server di prova; sincronizzazione → il PC ha ancora 3 connessioni e il server
    un documento con 3.
  - `Dopo_la_reimpostazione_le_modifiche_non_sincronizzate_restano` (Punto 2):
    - due PC sincronizzati;
    - B aggiunge una connessione senza sincronizzare;
    - l'amministratore reimposta (POST web, o `Store.ResetPassword` sullo stesso database);
    - A accede con la provvisoria e sincronizza;
    - B riceve `AuthFailed` col testo esatto, poi accede con la provvisoria e sincronizza;
    - alla fine A e B hanno tutte le connessioni, e la password di ciascuna connessione si legge.
  - `Con_la_stessa_generazione_un_documento_illeggibile_non_si_tocca` (resta il comportamento di oggi);
  - `Password_cambiata_altrove_niente_riaccessi_a_ripetizione`: dopo il cambio da un altro PC, 3 sincronizzazioni di fila
    → 1 sola chiamata `/v1/login` (contarle con un `DelegatingHandler` o col registro del server).
- [ ] **Passo 2:** filtro `SyncAccountTests` → le prove nuove falliscono.
- [ ] **Passo 3:** realizzare le cinque regole.
- [ ] **Passo 4:** filtro superato, poi tutto `tests/RdpManager.Tests` superato (circa 7 minuti).
- [ ] **Passo 5:** commit «RdpManager: la sincronizzazione non cancella più quando il documento sparisce o cambia password».

### Compito 6: `ChangePasswordAsync` e primo accesso con la provvisoria (Core)

**File:**
- Modifica: `src/RdpManager.Core/SyncService.cs` (`SignInAsync` 408, nuovo `ChangePasswordAsync`)
- Prova: `tests/RdpManager.Tests/SyncAccountTests.cs`

**Interfacce:**
- Produce:
  - `public sealed record SignInResult(bool MustChangePassword)`;
    `Task<SignInResult> SignInAsync(string url, string username, string password, CancellationToken ct = default)`.
  - `Task ChangePasswordAsync(ISyncDocumentAccess access, string currentPassword, string newPassword, CancellationToken ct = default)`.
    Errori:
    - `ArgumentException` («La password attuale non è giusta») se `currentPassword` ≠ quella salvata;
    - `SyncServerException` (`same_password`, ...) dal server.

Passi di `ChangePasswordAsync`:
1. Sincronizza.
2. Costruisce il blob dall'elenco unito, con chiave e password nuove: `SyncCrypto.Seal(nuovaChiave, utente, RdpmFile.Export(elenco, nuovaPassword))`.
3. Chiama l'endpoint con l'ETag salvato.
4. Su `conflict` risincronizza e riprova, al massimo 3 volte.
5. Salva password nuova (DPAPI), `Etag`, `Base`, `Generation`, `MustChangePassword = false`, e aggiorna `_auth`, `_key`
   e `_keyFor`. Il token resta.

- [ ] **Passo 1: prove che falliscono:**
  - `Cambio_password_e_l_altro_PC_si_riallinea`:
    - A cambia password;
    - B riceve `AuthFailed` («… è cambiata …»), accede con la nuova e sincronizza;
    - stesse connessioni, password delle connessioni leggibili con la nuova.
  - `Cambio_password_con_un_salvataggio_in_mezzo` (Punto 5): con `BeforePutForTests` B salva una connessione nuova poco
    prima del cambio → il cambio riesce e la connessione di B c'è.
  - `Password_attuale_sbagliata_non_cambia_niente`.
  - `Primo_accesso_con_la_provvisoria_chiede_di_cambiarla` (`SignInResult.MustChangePassword`, poi `ChangePasswordAsync`
    con la provvisoria come attuale → il login successivo dice `false`).
- [ ] **Passo 2:** filtro → fallisce.
- [ ] **Passo 3:** realizzare (adattare i chiamanti di `SignInAsync` in `src/RdpManager/UI` e `src/RdpManager.Linux`).
- [ ] **Passo 4:** filtro superato e build della soluzione.
- [ ] **Passo 5:** commit.

### Compito 7: finestre di RdpManager e rilascio 1.23.0

**File:**
- Crea: `src/RdpManager/UI/ChangePasswordDialog.cs`
- Modifica: `src/RdpManager/UI/SyncAccountDialog.cs` (pulsanti righe 16-95, `SignInAsync` 134)
- Modifica: `CHANGELOG.md`, `docs/sync-server-api.md` se serve
- Prova: `tests/RdpManager.Tests/UiChangePasswordDialogTests.cs` (nuovo) e `DialogLayoutTests.cs` (aggiungere il dialogo)

**Interfacce:**
- Consuma: `SyncService.ChangePasswordAsync`, `SignInResult`.
- Produce: `ChangePasswordDialog(SyncService sync, ISyncDocumentAccess access, string? knownCurrentPassword)`. Con
  `knownCurrentPassword` (la provvisoria) il campo «Password attuale» è nascosto e il titolo è «Scegli la tua password».

- [ ] **Passo 1: prove che falliscono:**
  - `Il_dialogo_controlla_le_password` (nuova = ripeti, regole minime uguali alla registrazione: riusare la stessa
    funzione di controllo);
  - `Con_la_provvisoria_non_chiede_la_password_attuale`;
  - il dialogo in `DialogLayoutTests` (niente sovrapposizioni a 100 % e 150 %).
- [ ] **Passo 2:** `dotnet test tests/RdpManager.Tests --filter "FullyQualifiedName~UiChangePasswordDialogTests|FullyQualifiedName~DialogLayoutTests"`
  → fallisce.
- [ ] **Passo 3:** realizzare:
  - «Cambia password…» in «Account e sincronizzazione», visibile con account;
  - dopo un accesso con `MustChangePassword` si apre subito «Scegli la tua password»; se si annulla, riga gialla
    «Stai usando una password provvisoria: sceglierne una tua» con il pulsante.
  - Verificare `src/RdpManager/UI/MainForm.Vpn.cs:187` (`VpnKeySync.ReRegisterAsync`): se il PC non è più un dispositivo
    dell'account di RdpManager (spostato da marshmelloVPN), RdpManager non deve registrarlo di nuovo. Se lo fa, impedirlo
    (con una prova).
- [ ] **Passo 4:**
  - tutto `tests/RdpManager.Tests` superato;
  - avvio vero di RdpManager con un account di prova sul server di casa: cambio password e finestra «Scegli la tua
    password»;
  - pulizia.
- [ ] **Passo 5:**
  - CHANGELOG 1.23.0 (cambio password, password dimenticata tramite amministratore, niente connessioni perse);
  - commit, poi `powershell -File scripts/release.ps1 -Version 1.23.0`;
  - controllo CI e pulizia di `dist/` e `artifacts/`.

---

## Parte 3 — marshmelloVPN 2.3.0 (repository `C:\Users\utente\Documents\marshmelloVPN`)

### Compito 8: Core — cambio password, spostamento, cambio utente

**File:**
- Modifica: `src/MarshmelloVpn.Core/SyncHttp.cs` (`LoginAsync` 167), `src/MarshmelloVpn.Core/SyncService.cs`
  (`SignInAsync` 139), `src/MarshmelloVpn.Core/VpnAccount.cs` (`VpnAccountSession.CallAsync` 75, `RenewAsync`)
- Crea: `src/MarshmelloVpn.Core/AccountSwitch.cs`
- Prova: `tests/MarshmelloVpn.Tests/AccountTests.cs` (nuovo; HTTP finto come in `AggiornamentoERinominaTests`)

**Interfacce:**
- Produce:
  - `LoginResult(string Token, bool MustChangePassword)`, come in RdpManager.
  - `SyncHttp.ChangePasswordAsync(string token, string currentSecret, string newSecret, CancellationToken ct)`: senza
    documento. Con 409 `document_required` → `SyncServerException` con il messaggio dei Vincoli.
  - `SyncHttp.MoveDeviceAsync(string token, string name, string fromUsername, string fromSecret, CancellationToken ct)`.
  - `SyncService.ChangePasswordAsync(string current, string next, CancellationToken ct)`;
    `Task<bool> SyncService.SignInAsync(...)` restituisce `MustChangePassword`.
  - `public sealed class PasswordChangedException : Exception`: la lancia `VpnAccountSession.CallAsync` quando il nuovo
    accesso riceve `password_changed`. Da lì in poi la sessione non rifà più accessi e rilancia subito.
  - `AccountSwitch.RunAsync(VpnAccount current, string url, string user, string password, string myAddress, string ownStatePath, Func<...> http = null, CancellationToken ct = default) -> Task<AccountSwitchResult>`;
    `AccountSwitchResult(bool Moved, string? DeviceName, bool MustChangePassword)`.
    Passi:
    1. Accesso al nuovo account (senza salvare).
    2. Elenco dei dispositivi. Se la riga con `myAddress` è del vecchio account, `MoveDeviceAsync` con il segreto del
       vecchio, ricavato dalla password salvata nel suo `SyncState`.
    3. Solo se lo spostamento riesce (o non serve): copia `account.sync` in `account-precedente.sync` (se esiste), poi
       salva il nuovo in `account.sync`.
    4. Se fallisce, eccezione e nessun file cambiato.

- [ ] **Passo 1: prove che falliscono:**
  - `Cambio_utente_sposta_il_PC_e_poi_salva_l_account`;
  - `Cambio_utente_con_nome_preso_non_cambia_niente` (Punto 4: `account.sync` byte per byte uguale, nessun
    `account-precedente.sync`);
  - `Cambio_utente_da_account_di_RdpManager_non_scrive_il_suo_file` (il file di RdpManager resta intatto);
  - `Se_il_PC_non_e_del_vecchio_account_si_cambia_e_basta`;
  - `Password_cambiata_ferma_i_riaccessi` (due `CallAsync` → un solo login finto, poi `PasswordChangedException`);
  - `Cambio_password_con_le_connessioni_di_RdpManager_rimanda_a_RdpManager` (testo esatto).
- [ ] **Passo 2:** `dotnet test tests/MarshmelloVpn.Tests --filter "FullyQualifiedName~AccountTests"` → fallisce.
- [ ] **Passo 3:** realizzare.
- [ ] **Passo 4:** filtro superato e tutto `tests/MarshmelloVpn.Tests` superato.
- [ ] **Passo 5:** commit.

### Compito 9: plancia — accesso, menu account, rilascio 2.3.0

**File:**
- Modifica: `src/RdpManagerVpn/PlanciaForm.cs` (riga account 173, `RefreshAccount` ~365, `SignIn` ~865)
- Modifica: `src/RdpManagerVpn/PlanciaDialogs.cs` (`SignInForm` 229: modalità «Registrati…» e «Cambia utente…»; nuovo
  `ChangePasswordForm`)
- Modifica: `src/RdpManagerVpn/NetworkBackend.cs` (`SignInAsync` 176 → `SwitchUserAsync`, `ChangePasswordAsync`)
- Modifica: `src/RdpManagerVpn/TrayApp.cs` (fumetto una volta su `PasswordChangedException`)
- Modifica: `CHANGELOG.md`, `README.md`, `docs/contratto-marshmellovpn.md` (endpoint usati)
- Prova: `tests/MarshmelloVpn.Tests/AccountTests.cs` (testi in `PlanciaText`) e prova di disegno come quelle esistenti
  della plancia

**Interfacce:**
- Consuma: Compito 8.
- Produce:
  - Senza account, al posto dell'elenco, un riquadro con server, utente, password, «Accedi» e «Registrati…» (codice di
    registrazione).
  - Il nome dell'account diventa un pulsante con menu: «Cambia utente…», «Cambia password…». Con
    `VpnAccountSource.RdpManager`, «Cambia password…» dice di farlo da RdpManager.
  - Il menu non ha «Esci».
  - Dopo un accesso con `MustChangePassword` si apre «Scegli la tua password».
  - Con `PasswordChangedException`: un fumetto una volta, e la plancia mostra il riquadro di accesso con «La password è
    cambiata: accedi con quella nuova».

- [ ] **Passo 1: prove che falliscono:**
  - `Senza_account_la_plancia_mostra_l_accesso`;
  - `Il_menu_dell_account_non_ha_Esci`;
  - `Password_cambiata_mostra_l_accesso_con_il_messaggio`;
  - i dialoghi nuovi si disegnano senza sovrapposizioni.
- [ ] **Passo 2:** filtro → fallisce.
- [ ] **Passo 3:** realizzare.
- [ ] **Passo 4:** tutto `tests/MarshmelloVpn.Tests` superato; avvio vero della plancia con l'account di prova.
- [ ] **Passo 5:** CHANGELOG 2.3.0, commit, `scripts/release.ps1` con la 2.3.0, controllo CI, pulizia.

### Compito 10: prova vera sul server di casa (dopo i tre rilasci)

- [ ] Account di prova `prova-account-<data>` creato con il codice di registrazione (mai stampare chiavi).
- [ ] Reimposta dal web con un amministratore. Poi accesso con la provvisoria da RdpManager e da marshmelloVPN, scelta
  della password, cambio password.
- [ ] Cambio utente su questo PC verso l'account di prova e ritorno. Il PC si sposta, l'indirizzo resta 10.66.0.9 e
  `ping 10.66.0.1` non si interrompe mai (in background per tutta la prova).
- [ ] Connessioni di RdpManager del vero account intatte: stesso numero di prima, una si apre.
- [ ] Cancellazione dell'account di prova: `DELETE /v1/admin/accounts/{nome}` dal NAS, dove c'è la chiave. Il PC deve
  essere tornato al vero account prima.
- [ ] Pulizia dei file di prova.
