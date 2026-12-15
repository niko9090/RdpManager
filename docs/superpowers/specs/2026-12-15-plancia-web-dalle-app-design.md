# Amministrazione dalla plancia delle app: la plancia web già con l'accesso fatto

Data: 15/12/2026. Riguarda rdpm-sync (server 1.5.0), RdpManager per Windows e Linux, marshmelloVPN per Windows e
Android.

## Perché

L'utente: «devo poter entrare nella parte amministrazione anche attraverso la plancia del programma».

Oggi l'amministrazione sta solo nella plancia web del server, `/vpn`, e ci si entra con utente e password:
- modificare ed eliminare i PC;
- impostare l'IP fisso e i giorni della scadenza;
- cambiare l'account di un PC;
- reimpostare le password.

Le app hanno già l'account aperto, ma per arrivarci bisogna aprire il browser, trovare l'indirizzo e accedere di nuovo.

## Scelta

Nella plancia di ogni app c'è un pulsante **«Amministrazione»**. Apre la plancia web nel browser **con l'accesso già
fatto**, con lo stesso account dell'app.

Le alternative scartate:
- **rifare le schermate di amministrazione dentro ogni app** (Windows Forms, Avalonia, Android): costano il triplo e
  ogni funzione nuova della plancia web andrebbe rifatta tre volte;
- **un browser dentro l'app** (WebView2 e simili): è una dipendenza in più per la stessa pagina.

Chi non è amministratore nella plancia web modifica ed elimina solo i propri PC (gli altri li vede soltanto), come oggi:
il pulsante serve anche a lui. Quello che si può fare lo decide il server, come oggi: le app non controllano niente.

## Server (rdpm-sync 1.5.0)

1. **`POST /v1/web/link`**, autenticata come le altre rotte `/v1` (token dell'app e `X-Device-Name`), senza corpo.
   - Crea un **codice monouso**: 32 byte casuali, in base64url. Vale **60 secondi**, è legato all'account del token e
     si conserva in memoria solo come SHA-256. Se il server si riavvia, il codice non vale più.
   - Risponde 200 con `{ "path": "/vpn/entra?c=<codice>", "expiresInSeconds": 60 }`. Il percorso è relativo: l'app
     ci mette davanti l'indirizzo del server che usa già, perché dietro Caddy il server non sa il proprio nome pubblico.
   - Senza token valido: 401 come le altre rotte.
2. **`GET /vpn/entra?c=<codice>`**
   - **Codice valido** (non scaduto, non usato): lo segna come usato e crea la sessione web **esattamente come
     `POST /vpn/accesso`**: `store.IssueToken(account, WebSessionLifetime, "web")` e lo stesso cookie `rdpm_web`
     (HttpOnly, SameSite=Strict, Secure come oggi). Poi porta a `/vpn`.
     - Il cookie è SameSite=Strict e la pagina arriva da fuori, cioè da un'app. Per questo non si risponde con un 302:
       si risponde con una paginetta che va a `/vpn` da sola (`<meta http-equiv="refresh" content="0;url=/vpn">` più un
       link «Apri la plancia»). Così la navigazione verso `/vpn` parte dallo stesso sito e il cookie viaggia di sicuro.
   - **Codice sbagliato, scaduto o già usato:** la pagina di accesso normale, con il messaggio «Il collegamento è
     scaduto: accedi con utente e password, oppure riaprilo dall'app». Risposta 400.
   - **Tentativi:** i codici sbagliati contano nello stesso limitatore dei tentativi di accesso, per IP.
   - **Intestazioni** di tutte e due le risposte: `Cache-Control: no-store` e `Referrer-Policy: no-referrer`.
3. **Registro:** una riga «plancia web aperta dall'app» con utente e nome del dispositivo. Mai il codice.
4. **Pulizia:** i codici scaduti si tolgono dalla memoria quando se ne crea uno nuovo. Al massimo 5 codici validi per
   account: il sesto sostituisce il più vecchio.
5. **Versione:** 1.5.0 in `RdpmSync.csproj`; in `docker-compose.yml` l'immagine diventa `rdpm-sync:1.5.0`. Il LEGGIMI
   del server e `docs/sync-server-api.md` descrivono la rotta nuova.

## App

**Il pulsante «Amministrazione»** sta nella plancia, vicino ai comandi che riguardano tutti i PC. Si usa solo con
l'account aperto; senza account è disattivato, con il suggerimento «Accedi all'account per aprire l'amministrazione».

Quando lo si preme:
1. l'app chiama `POST /v1/web/link`, con il rinnovo del token su 401 come nelle altre chiamate;
2. apre nel browser di sistema `indirizzo-del-server + path`: su Windows con la shell, su Linux con `xdg-open`, su
   Android con un Intent `ACTION_VIEW` o una Custom Tab;
3. **errori:**
   - **404 o 405** (server più vecchio della 1.5.0): apre `indirizzo-del-server/vpn`, cioè la pagina di accesso, e
     dice «Il server è vecchio: accedi con utente e password»;
   - **rete giù o 5xx:** messaggio «Non riesco a raggiungere il server: riprova fra poco».

Il codice non si scrive mai nel registro dell'app.

L'indirizzo del server è quello dell'account, lo stesso delle altre chiamate. Se l'account usa l'indirizzo interno
della VPN, va bene lo stesso: il browser passa dalla VPN come l'app.

## Fuori da questo lavoro

- Le schermate di amministrazione dentro le app.
- Cambiare quello che la plancia web permette.
