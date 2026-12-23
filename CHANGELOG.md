# Novità di RdpManager

## 1.27.0 (23/12/2026)

**marshmelloVPN con i nomi nuovi**
- RdpManager riconosce marshmelloVPN anche con i nomi nuovi della 3.0.

**L'elenco dei PC della VPN si vede solo con la VPN accesa**
- La Plancia legge l'elenco dei PC sempre e solo dal server dentro la VPN (`http://10.66.0.1:8787`, oppure `urlInterno` del file di configurazione del client), con lo stesso account. L'elenco non si prende mai dall'indirizzo pubblico del server.
- Prima di ogni richiesta all'indirizzo interno l'app guarda, in quel momento, se la scheda della VPN ha un indirizzo della VPN (`10.66.0.N`). Conta solo la scheda della VPN nostra: «marshmelloVPN», «RdpManagerVPN» (marshmelloVPN 2.x) o quella del tunnel integrato, e su Linux anche un'interfaccia WireGuard. Lo stesso indirizzo su un'altra scheda (una LAN aziendale o un'altra VPN con la stessa rete) non conta. Se no, la VPN è spenta e non parte niente, neanche il token dell'account: niente elenco e al suo posto «L'elenco dei PC si vede solo con la VPN accesa.». Su Windows, sotto, c'è la riga della VPN di questo PC con il pulsante per accenderla.
- La richiesta parte dall'indirizzo di questo PC nella VPN e non passa dal proxy del sistema: se il tunnel cade, non va da nessun'altra parte. Vale per ogni chiamata dell'app verso un indirizzo `10.66.0.N`.
- Con la VPN accesa e il server che non risponde entro 4 secondi, la Plancia dice «Il server non risponde dentro la VPN: riprova fra poco.» e «Amministrazione» resta acceso.
- Se l'indirizzo interno risponde 401, o dice che la richiesta non arriva dalla VPN, la Plancia dice «Il server non riconosce la VPN di questo PC: riprova fra poco.» e nel registro c'è una riga (una volta, non a ogni lettura). Su un 401 dall'indirizzo interno l'app non rifà l'accesso: un token nuovo si chiede solo all'indirizzo dell'account.
- «Amministrazione» apre la plancia web sull'indirizzo interno del server. Il pulsante guarda la VPN in quel momento, non l'ultimo elenco: con la VPN spenta è spento, il suggerimento dice «Si apre solo con la VPN accesa», e se lo si preme lo stesso non chiede il codice e non apre niente.
- Linux: la scheda di WireGuard, che non dice se è collegata, conta come accesa finché esiste. Si riconosce dal nome del tunnel di RdpManager o dal tipo (DEVTYPE=wireguard).
- La cartella marshmelloVPN non cambia con la VPN spenta: nel registro c'è il motivo. L'indirizzo del server nella sua rete si legge lo stesso dall'indirizzo pubblico, così un PC nella stessa casa del server lo segue anche col tunnel giù.
- Il nome di questo PC nella VPN, che serve per i file, non dipende più dall'elenco: si cerca fra i PC dell'account, riconoscendo questo PC dall'indirizzo del profilo della VPN o da quelli delle sue schede.
- Va bene anche con il server 1.5.0, che dà l'elenco a tutti: con la VPN accesa tutto come prima.
- Col server 1.6.0 la Plancia mostra solo i PC del tuo account: gli altri account non si vedono.
- Windows: la riga della VPN di questo PC sotto la Plancia usa le parole di marshmelloVPN per Android: «Questo PC: VPN spenta», «Questo PC: Mi collego…», «Questo PC: Non collegato: il server non risponde».

**Server rdpm-sync 1.6.0: elenco e plancia web solo dalla VPN**
- L'elenco dei PC (`GET /v1/vpn/overview`) lo vede solo chi arriva dal tunnel, cioè da un indirizzo `10.66.0.N`. Da fuori la risposta ha l'elenco vuoto e `"vpnRequired": true`; l'indirizzo del server nella sua rete c'è lo stesso.
- La plancia web (`/vpn` e tutte le sue pagine) da fuori risponde «La plancia si apre solo da un PC o da un telefono con la VPN accesa.», senza modulo di accesso. Non conta come accesso sbagliato, e un codice dell'app non si consuma.
- Conta l'indirizzo vero della connessione, mai l'intestazione X-Forwarded-For: chi passa dal proxy HTTPS è sempre «da fuori», qualunque cosa scriva.
- Ogni account vede solo i suoi PC: l'elenco per le app ha solo i PC dell'account con cui si è fatto l'accesso, anche per un amministratore, e niente peer messi a mano. Nella plancia web chi non è amministratore vede solo i suoi PC; gli amministratori li vedono tutti, per gestirli.
- Accesso, registrazione, documento, i PC del proprio account, file, collegamento via HTTPS e `/health` restano uguali da fuori. Nessuna impostazione nuova. Prima vanno aggiornate le app, poi il server.
- Nuovo `GET /v1/vpn/hosts`, per marshmelloVPN: i nomi e gli indirizzi dei PC per il file hosts, senza token e solo dalla VPN. Il server riconosce il PC dal suo indirizzo nel tunnel e gli dà solo i PC del suo account, lui compreso; un indirizzo che non è di un PC gestito riceve un elenco vuoto. Da fuori, e dal server stesso, `403 vpn_required`.

**Server rdpm-sync 1.6.0: account separati anche nella rete**
- I PC di account diversi non si raggiungono più fra loro dentro la VPN; quelli dello stesso account sì.
- La rete di casa del server la raggiungono solo gli account col permesso «rete di casa». Lo cambia un amministratore dalla plancia web, nella tabella degli account. Gli account che c'erano già lo hanno acceso, così nessuno perde quello che aveva; quelli nuovi partono spenti.
- Internet e l'uscita da casa restano come prima, e così i peer messi a mano in wg0.conf, per il loro indirizzo nella VPN (le altre reti dietro un peer no: vedi il LEGGIMI del server). Se il DNS dei profili sta nella rete di casa, resta raggiungibile per tutti.
- Anche le reti delle schede di rdpm-sync (la rete dei contenitori, con il gateway verso l'host) le raggiungono solo gli account col permesso, sempre, anche con `RDPM_VPN_HOME_NET` impostata.
- Una rete di casa che contiene la rete della VPN (per esempio `10.0.0.0/8`) non si usa, e il registro e `/health` lo dicono chiaro: vanno scritte le sottoreti vere.
- Un indirizzo lasciato da un account non va a un altro account per 2 minuti, il tempo che le regole nuove siano applicate.
- Il server non tocca le regole della rete: le scrive in un file nella cartella condivisa col contenitore wireguard, che le applica. Per questo va ricostruita anche l'immagine di wireguard. Finché non è ricostruita tutto resta come prima, e `/health` lo dice («separazione non applicata»).
- `/health` ha il campo `isolation`: dice se la separazione è applicata e se sono le ultime regole. Da fuori solo sì o no; il testo, con il motivo, solo dalla VPN o dal server stesso.
- Finché la separazione non è applicata e aggiornata, rdpm-sync scrive un errore nel registro ogni 5 minuti e la plancia web lo mostra in rosso agli amministratori.
- Il server stesso (`10.66.0.1`) non conta come «dalla VPN»: solo i PC, da `10.66.0.2` a `10.66.0.254`. Con `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` il server scrive un avviso all'avvio.
- Nella plancia web chi non è amministratore non scopre più niente dei PC degli altri account: un PC di un altro account è «PC non trovato» come uno che non c'è, e un indirizzo occupato è solo «Indirizzo non disponibile». La pagina d'accesso dice di aprire la plancia solo dall'app.
- La migrazione del permesso «rete di casa» si fa in una transazione sola: se il server si ferma a metà, al riavvio si rifà da capo.
- Il LEGGIMI del server ha la messa in opera con podman, con il controllo di `/health` come fine del deploy, e i limiti da sapere (connessioni già aperte, peer messi a mano con altre reti, LAN verso la VPN, ritorno alla 1.5).
- Impostazioni nuove, facoltative: `RDPM_VPN_HOME_NET` (le reti di casa, se non si leggono da wg0.conf) e `RDPM_VPN_ISOLATION=0` per spegnere la separazione.

**Contenitore wireguard per la 1.6.0**
- Il contenitore applica solo le righe che rdpm-sync scrive (la catena `RDPM-ISOLA` con indirizzi IPv4, `ACCEPT` e `DROP`): con altro nel file non applica niente e `/health` lo dice.
- Se il salto verso la catena non è più il primo di FORWARD, o la catena è cambiata a mano, entro 5 secondi il contenitore la rimette com'era.
- Il servizio della separazione parte dopo `svc-wireguard`, che accende i tunnel, e prima del primo iptables aspetta che ci sia wg0 e poi altri 5 secondi. Ogni iptables (anche nel modello di wg0.conf e nell'uscita da casa) aspetta il lock fino a 5 secondi invece di fallire: un PostUp non fa più cadere il tunnel. Per un wg0.conf di prima, il comando è nel LEGGIMI di wireguard.

## 1.26.2 (16/12/2026)

**Linux: la VPN automatica non si arrende più**
- Con NetworkManager un'accensione non riuscita si riprova dopo 1, 2, 5 e 15 minuti, poi ogni 15 minuti, per sempre. Prima, dopo tre accensioni non riuscite di fila, RdpManager smetteva fino al riavvio. Se cambia la rete riprova subito, e una VPN riaccesa a mano dopo i fallimenti torna sorvegliata come prima.
- Con wg-quick ogni prova chiede la password, quindi RdpManager ne chiede al massimo due alla volta. Le due richieste tornano disponibili a ogni cambio di rete, un'ora dopo l'ultima richiesta, quando accendi la VPN a mano e con «Ricollega». Una password annullata o lasciata scadere conta, ma non ferma più la VPN per sempre.
- Quando con wg-quick non può chiedere altre password, RdpManager lo dice una volta: «VPN ferma: premi Ricollega». Nella barra di stato compare il pulsante «Ricollega», che riprova subito.
- Con wg-quick, se il server cambia indirizzo IP, RdpManager cerca di nuovo l'indirizzo e cambia solo quello nel tunnel, con una sola richiesta della password, invece di passare al collegamento via HTTPS.
- Con wg-quick, quando la riconferma dà a questo PC un indirizzo nuovo, il tunnel si riaccende da solo al controllo dopo, con due richieste della password. L'avviso «spegni e riaccendi marshmelloVPN» resta solo se per ora non può chiederne altre.
- Una richiesta della password lasciata aperta si chiude dopo 2 minuti; nmcli, ip e wg hanno al massimo 30 secondi. Prima una finestra della password ignorata poteva bloccare la VPN per sempre. «Spegni» non aspetta più una richiesta della password aperta: la chiude e spegne.
- Dove il ping al server dentro la VPN non si può fare, dalla terza volta di fila RdpManager prova la porta 8787 del server dentro il tunnel (quella di rdpm-sync). Se il server risponde, anche solo rifiutando, il tunnel funziona. Se non si sa nemmeno così, con NetworkManager dopo 5 minuti prova l'altro modo di collegarsi, al massimo ogni 15 minuti. Con wg-quick no: non chiede la password alla cieca.
- Nel controllo della VPN la riconferma, il supervisore, il recupero della chiave e la richiesta del profilo hanno ognuno il suo blocco: un errore inatteso in uno non salta gli altri. Finisce nel registro col tipo di errore, e lo stesso errore si scrive una volta ogni 15 minuti, non a ogni controllo.
- Un PC senza profilo della VPN, con l'accesso all'account fatto, lo chiede al server ogni 15 minuti, non solo all'avvio.

**Linux: «Avvia all'accesso»**
- In Impostazioni › Generale c'è «Avvia all'accesso, nell'area di notifica», accesa di base. Se la VPN si collega da sola, o col ruolo «Gestore marshmelloVPN», RdpManager mette una voce in ~/.config/autostart: dopo un riavvio parte nascosto nell'area di notifica e la VPN riparte. Senza area di notifica parte ridotto a icona.
- Spegnendo l'opzione, o la connessione automatica della VPN, la voce si toglie. Una voce con lo stesso nome fatta a mano non si tocca. Con l'AppImage la voce avvia l'AppImage.

**Windows: il passaggio a marshmelloVPN non resta bloccato**
- Se il tunnel integrato è acceso ma non parla col server da più di 24 ore, il passaggio a marshmelloVPN si fa lo stesso. Prima RdpManager aspettava per sempre un tunnel sano. Il conto parte dalla prima volta che RdpManager lo vede così, e un tunnel spento a mano non conta.
- In quel caso il passaggio controlla prima la configurazione del tunnel integrato: se non si legge o non ha le chiavi, non scarica niente e riprova dopo 24 ore. L'importazione di marshmelloVPN vuole comunque una risposta del server entro 30 secondi; se non arriva torna indietro, il tunnel integrato resta com'era e si riprova dopo 24 ore.
- marshmelloVPN installata ma senza un tunnel suo (passaggio mai arrivato in fondo: né migrato.txt né vpn.conf) non conta più come «la VPN la gestisce marshmelloVPN». Il tunnel integrato si riaccende ancora e il passaggio si rifà. Se il gestore dei servizi di Windows non risponde, il profilo della VPN integrata non si mette da parte.
- Il servizio del tunnel integrato si riavvia da solo se cade per un errore: dopo 5 secondi, 30 secondi e poi ogni minuto, con il conto che si azzera dopo 24 ore. È la stessa regola del servizio di marshmelloVPN. Vale dalla prossima volta che RdpManager crea il servizio, cioè quando accende la VPN con una configurazione nuova.

## 1.26.1 (16/12/2026)

**Linux: un DNS che non risponde non tiene giù la VPN**
- Il nome del server della VPN lo cerca RdpManager, sulla rete del PC, e a WireGuard passa l'indirizzo IP: NetworkManager e wg-quick non lo cercano più da soli, magari col DNS di un tunnel che non porta niente.
- Se il DNS non risponde, per esempio al lavoro con un DNS che filtra il nome, RdpManager chiede l'indirizzo con DNS-over-HTTPS a 1.1.1.1 e a 8.8.8.8, tutti e due insieme, per 3 secondi al massimo. Se non risponde neanche quello usa l'ultimo indirizzo con cui la VPN ha funzionato, salvato per quel nome.
- Se non trova niente la VPN resta com'è: un tunnel acceso non si tocca, e RdpManager riprova ogni 30 secondi e a ogni cambio di rete, anche col collegamento via HTTPS. Prima, con wg-quick, dopo tre accensioni non riuscite smetteva di provare.
- Nel registro c'è una riga con la fonte dell'indirizzo: «rete», «DNS-over-HTTPS» o «IP salvato». Come marshmelloVPN per Windows e Android.
- Come nella revisione di Windows e Android: da DNS-over-HTTPS e nel file salvato valgono solo indirizzi pubblici (un indirizzo privato del DNS di casa o del portale di un albergo si usa una volta e non si salva), 0.0.0.0 e 127.x valgono come «non trovato» anche per il collegamento via HTTPS, nessun errore fa saltare l'IP salvato, il file si scrive in un colpo solo e lo legge solo l'utente, e tutta la ricerca, nomi insieme e collegamento via HTTPS compreso, dura al massimo 7 secondi.

## 1.26.0 (15/12/2026)

**«Amministrazione» nella Plancia: la plancia web del server con l'accesso già fatto**
- Nella Plancia, accanto ad «Aggiorna», c'è il pulsante «Amministrazione». Apre nel browser la plancia web del server con lo stesso account del programma, senza scrivere utente e password: lì si modificano ed eliminano i PC e si imposta l'IP fisso; gli amministratori cambiano anche l'account di un PC e i giorni della scadenza, e reimpostano le password.
- Quello che si può fare lo decide il server, come prima: chi non è amministratore modifica solo i PC del suo account.
- Senza accesso all'account il pulsante è spento, e il suggerimento dice «Accedi all'account per aprire l'amministrazione».
- Il programma chiede al server un codice che vale 60 secondi e una volta sola, e non lo scrive mai nel registro. Serve il server 1.5.0: con uno più vecchio si apre la pagina di accesso della plancia web e il programma dice «Il server è vecchio: accedi con utente e password». Se il server non risponde, il browser non si apre e il programma lo dice.
- Su Windows si apre il browser predefinito, su Linux con xdg-open.

**Un solo nuovo accesso quando l'accesso scade durante un file**
- Se l'accesso all'account scade mentre i pezzi di un file vanno o vengono, RdpManager rifà l'accesso una volta sola: i pezzi lo aspettano tutti e riprovano col nuovo. Prima ogni pezzo rifaceva il suo, fino a 8 accessi insieme.

**I file in arrivo si salvano da soli, senza domande**
- Un file mandato da un altro PC si scarica da solo appena è pronto sul server: anche con la Plancia chiusa, con RdpManager nascosto nell'area di notifica e con il programma bloccato dal PIN. Niente più finestra «File in arrivo» con «Accetta» e «Rifiuta», niente scelta della cartella e niente conferme. I messaggi di testo aspettano lo sblocco del PIN.
- Il file va nella cartella scelta in Impostazioni › Generale › «Cartella dei file in arrivo». Se è vuota va nella cartella Download dell'utente; su Linux quella di XDG_DOWNLOAD_DIR, altrimenti ~/Download o ~/Downloads. Se c'è già un file con lo stesso nome, quello nuovo diventa «nome (1)»: non si sovrascrive niente.
- A file salvato compare solo un avviso «Ricevuto «nome» da PC»: il fumetto dell'area di notifica su Windows, una notifica del desktop su Linux. Cliccandolo si apre la cartella. Su Linux senza notify-send l'avviso va nella barra di stato.
- Un file che non vuoi si può ancora rifiutare dall'elenco «Trasferimenti» della Plancia: per i file in arrivo il pulsante si chiama «Rifiuta», cancella la parte già scaricata e il server non lo propone più.
- Chi manda il file vede «nome inviato a PC», senza più «Il PC deve accettarlo».
- Vale con i pezzi (rdpm-sync 1.4.0) e con un server più vecchio.
- Se sullo stesso PC c'è anche marshmelloVPN, che ora scarica anche lui da solo, un file lo riceve una sola delle due app: quella che comincia per prima. L'altra lo salta senza dire niente, e se il file sparisce dal server perché l'ha già ricevuto l'altra app, la riga sparisce senza avvisi. Lo stesso per i messaggi di testo: li mostra solo l'app che li prende per prima.
- Se metti in pausa un file e intanto lo prende marshmelloVPN, alla ripresa in «Trasferimenti» compare «lo sta ricevendo l'altra app (marshmelloVPN): aspetto che finisca…». Se marshmelloVPN lo lascia a metà, RdpManager riparte dai pezzi che aveva.

**Linux: il collegamento via HTTPS rifiutato si riprova dopo 2 minuti, non dopo un'ora**
- Se il relay del server risponde 404, 400 o 426 (un proxy, il server che si riavvia), in «Automatico» RdpManager lo riprova dopo 2 minuti. Prima lo escludeva per un'ora: al lavoro, con WireGuard in UDP bloccato, la VPN restava giù un'ora intera, e spegnerla e riaccenderla non bastava.
- Con «Sempre via HTTPS» si riprova dopo 2 minuti se intanto WireGuard in UDP non risponde. Se l'UDP risponde resta l'ora, e un tunnel che funziona non si interrompe.
- Nel registro il rifiuto si scrive una volta sola, non a ogni tentativo. Come marshmelloVPN per Windows e Android.

## 1.25.0 (15/12/2026)

**La riconferma della VPN arriva anche quando il tunnel non porta niente**
- La riconferma del profilo VPN parte sempre un minuto dopo l'avvio e poi ogni 15 minuti, anche quando la VPN non porta traffico, per esempio perché il server aveva tolto il PC. Prima, se il controllo della VPN dava un errore a ogni giro, la riconferma non partiva.
- Se l'account usa l'indirizzo interno del server, quello che si raggiunge solo dalla VPN, la riconferma usa l'indirizzo pubblico salvato: così un PC tolto dal server rientra lo stesso. Se un indirizzo pubblico non c'è, salta il giro e lo scrive una volta sola nel registro.
- Quando il server dà al PC un altro indirizzo, RdpManager cambia solo indirizzo e nome: le reti, il DNS e l'endpoint che hai messo a mano nel profilo restano.
- Se il profilo manda tutto il traffico nella VPN, o su Linux con wg-quick e un DNS nel profilo, un PC tolto dal server rientra solo dopo che hai spento la VPN.

**RdpManager si aggiorna da solo, senza chiedere niente**
- Su Windows, nella versione installata, l'aggiornamento scaricato e verificato con SHA256SUMS si installa da solo: niente più striscia con le domande e niente UAC.
- Se non ci sono sessioni aperte, RdpManager si chiude, si aggiorna e si riapre com'era: visibile, oppure nascosto nell'area di notifica se era lì. Aspetta un minuto dopo l'ultima sessione chiusa, e non lo fa mentre usi la finestra o hai aperto un'altra finestra di RdpManager.
- Se ci sono sessioni aperte, non ne chiude mai nessuna: si aggiorna quando chiudi l'ultima, oppure quando chiudi il programma (allora senza riaprirlo). Allo spegnimento di Windows non si aggiorna.
- Dopo l'aggiornamento resta solo la striscia verde «Fatto! RdpManager è aggiornato alla X».
- Se l'aggiornamento non riesce, torna la versione di prima, il registro ha una riga e RdpManager riprova dopo 24 ore, senza finestre.
- Non serve l'amministratore: RdpManager è installato per l'utente, quindi nessun servizio o attività come SYSTEM deve eseguire file che l'utente può modificare.
- Da *Aiuto › Controlla aggiornamenti* resta la striscia con «Aggiorna ora», «Alla chiusura» e «Più tardi». La versione portatile mostra ancora il link alla release.
- Su Linux l'AppImage si aggiorna da sola nello stesso modo e il programma si riapre quando non ci sono sessioni. I pacchetti .deb e .rpm chiedono la password di amministratore, quindi mostrano solo una riga nella barra di stato e si installano da *Aiuto, Controlla aggiornamenti*. Anche lì le sessioni aperte non si chiudono più.

**File fra i PC senza limite di grandezza, a pezzi, con pausa e ripresa**
- I file che mandi dalla Plancia con «Invia file…» e quelli che arrivano dagli altri PC non hanno più limiti di grandezza: passano a pezzi da 8 MB, 4 alla volta, ognuno controllato col suo SHA-256. Quanti pezzi alla volta (da 1 a 8) si sceglie in Impostazioni › Generale › «File fra i PC».
- Nella Plancia, sotto l'elenco dei PC, «Trasferimenti» mostra ogni file che va o viene: nome, a chi o da chi, barra, velocità e tempo che manca, con «Pausa», «Riprendi» e «Annulla». I trasferimenti continuano anche a Plancia chiusa; a trasferimento finito la riga sparisce con il messaggio di sempre.
- Con «Riprendi», e da soli dopo un riavvio dell'app o del PC, si mandano o si scaricano solo i pezzi che mancano. Quelli messi in pausa restano in pausa. Se la rete cade o il server si riavvia, il pezzo si riprova da solo, con attese che crescono fino a un minuto, finché non metti in pausa o annulli.
- Il file in arrivo si scrive in «nome.part» nella cartella scelta e prende il nome vero solo se l'impronta coincide con quella del server. Se non coincide si riscarica tutto una volta; se ancora non torna, RdpManager dice «File arrivato rovinato» e il file resta sul server.
- Se il file da mandare cambia sul disco mentre è in pausa, l'invio si annulla e RdpManager lo dice. Se il server non ha più un invio lasciato a metà (scaduto), si ricomincia da capo una volta sola, dicendolo.
- Se il server non ha più un invio già completato, RdpManager non ricomincia da capo: dice che probabilmente il destinatario l'ha già ricevuto. Se annulli un invio che sul server è già pronto, RdpManager lo dice: a quel punto può rifiutarlo solo chi lo riceve.
- Un file in arrivo dal server di prima della 1.4.0 non ha l'impronta: in quel caso non si controlla e non si calcola niente.
- Mentre un file va o viene, l'aggiornamento automatico aspetta. Quelli in pausa non lo fermano.
- Se sul server non c'è spazio, l'invio si ferma subito con un messaggio che dice quanto spazio è libero. Senza accesso all'account il trasferimento va in pausa e si riprende dalla Plancia dopo l'accesso.
- Serve rdpm-sync 1.4.0. Con un server più vecchio i file passano come prima, in una sola richiesta e senza pausa, e resta il limite di grandezza del server. RdpManager però non interrompe più un file dopo 15 minuti: si ferma solo se per 2 minuti non passa niente.

**Server rdpm-sync 1.4.0**
- I PC che non si collegano da tanto (30 giorni, si cambia dalla plancia; 0 = mai) perdono l'indirizzo VPN e spariscono dall'elenco. Quelli con «IP fisso», scelto dalla plancia, restano sempre.
- Dalla plancia ogni PC si può modificare (nome, indirizzo, IP fisso) ed eliminare.
- I file fra i PC non hanno più un limite di grandezza: conta solo lo spazio libero sul disco del server. Passano a pezzi, con pausa e ripresa.

## 1.24.0 (14/12/2026)

**La VPN si riconferma da sola col server**
- Un minuto dopo l'avvio e poi ogni 15 minuti, finché sei nell'account, RdpManager chiede di nuovo al server il profilo VPN di questo PC. Così un PC tolto dalla rete perché non si collegava da tempo, o eliminato dalla plancia ma ancora in uso, ci rientra da solo, di solito con lo stesso indirizzo.
- Se dalla plancia cambi l'indirizzo di un PC, il PC lo prende entro 15 minuti e la VPN si ricollega da sola. Su Linux con wg-quick, che chiederebbe la password di amministratore, RdpManager invece ti avvisa di spegnere e riaccendere marshmelloVPN. Se la VPN passa via HTTPS, resta via HTTPS.
- Se dalla plancia cambi solo il nome, il PC lo salva e la VPN non si interrompe.
- Se il server non risponde o rifiuta (per esempio perché il PC è stato spostato in un altro account), non cambia niente e RdpManager riprova dopo 15 minuti, senza riempire il registro.
- I profili VPN caricati da file senza account non si riconfermano. Su Windows, dove è installato marshmelloVPN, se ne occupa lui.
- Per togliere i PC inattivi e cambiare indirizzo e nome dalla plancia serve il server rdpm-sync 1.4.0. Con un server più vecchio un PC eliminato dalla plancia rientra lo stesso da solo, ma può prendere un altro indirizzo.

**VPN su Linux: collegamento di riserva via HTTPS**
- Certe reti (per esempio il firewall di un'azienda) bloccano WireGuard. Se il tunnel non risponde entro 20 secondi, la VPN di RdpManager per Linux passa da sola al collegamento via HTTPS, verso lo stesso server della sincronizzazione: passa dove passa la plancia. Serve rdpm-sync 1.3.0.
- Il tunnel passa via HTTPS solo dopo che il collegamento si è aperto davvero (al massimo 5 secondi). Se il server non ha il collegamento via HTTPS, o la rete blocca anche quello, la VPN resta su WireGuard e riprova più tardi.
- Con NetworkManager non chiede niente. Con wg-quick chiede la password di amministratore al massimo due volte ogni volta che accendi la VPN: per passare via HTTPS e, se poi quel collegamento non risponde, per tornare a WireGuard.
- Senza rete (Wi-Fi spento, PC appena acceso dalla sospensione) la VPN aspetta e non cambia niente.
- Nella finestra marshmelloVPN c'è la scelta «Collegamento: Automatico / Sempre via HTTPS». Quando la VPN passa via HTTPS, lo stato dice «Accesa via HTTPS» e compare un avviso.
- Se cambi rete (per esempio dal Wi-Fi di casa a quello dell'ufficio), con NetworkManager la VPN riprova prima WireGuard.
- Se il server cambia indirizzo nella sua rete mentre la VPN passa via HTTPS, il collegamento resta com'è e non chiede niente: il nuovo indirizzo si usa quando la VPN torna a WireGuard.
- Un proxy indicato nelle variabili `https_proxy` o `http_proxy` si usa da solo.
- Se nessun modo risponde (server spento o Internet assente), la VPN riprova dopo 2 minuti.

## 1.23.1 (11/12/2026)

**Il server della VPN cambia macchina: i PC lo seguono da soli**
- L'indirizzo del server nella rete di casa si riceveva una volta sola, alla registrazione: se il server traslocava su un'altra macchina della stessa rete, i PC in casa continuavano a cercarlo al vecchio indirizzo e andava corretto a mano su ognuno. Adesso RdpManager lo riceve dal server insieme all'elenco dei PC (all'avvio e a ogni sincronizzazione, ogni 5 minuti): se è cambiato lo salva nel profilo e si ricollega al nuovo indirizzo. Chiavi e indirizzo VPN del PC non cambiano e non serve registrarlo di nuovo.
- Su Linux con NetworkManager il ricollegamento è automatico; con wg-quick (che chiede la password di amministratore) RdpManager avvisa di spegnere e riaccendere marshmelloVPN. Su Windows vale per la VPN integrata; dove è installato marshmelloVPN se ne occupa lui (dalla 2.4.1).
- Serve il server rdpm-sync 1.3.1 o più recente (incluso in questa versione: l'elenco dei PC porta l'indirizzo di adesso, `RDPM_VPN_LAN_ENDPOINT`); con un server più vecchio tutto resta come prima.

## 1.23.0 (06/12/2026)

**Password dell'account**
- Da «Account e sincronizzazione» › «Cambia password…» scegli una password nuova per l'account: le tue connessioni, con le loro password, restano tutte e si cifrano di nuovo con quella nuova. Gli altri tuoi PC, alla prossima sincronizzazione, ti dicono di accedere con la password nuova.
- Se hai dimenticato la password, l'amministratore del server te ne dà una provvisoria dalla pagina web: al primo accesso RdpManager ti chiede subito di scegliere la tua («Scegli la tua password»). Se annulli, resta un avviso giallo con il pulsante per farlo dopo.
- Finché usi la password provvisoria, RdpManager non sincronizza le connessioni («Scegli la tua password per sincronizzare le connessioni.»): la provvisoria la conosce anche l'amministratore, e con lei le password delle connessioni non vanno mai sul server. Appena scegli la tua password partono tutte, cifrate con quella.
- Dopo un cambio o una reimpostazione della password non si perde nessuna connessione, nemmeno quelle modificate su un altro PC nel frattempo.
- Le versioni di RdpManager precedenti alla 1.23.0 non sanno cambiare la password e, dopo un cambio fatto sull'account, non si sincronizzano più: aggiornale su tutti i tuoi PC.
- Se sbagli la password attuale o scegli una uguale a una già usata, la finestra lo spiega e resta aperta per correggere. Se la rete cade proprio mentre cambi, ti dice che il server potrebbe aver già ricevuto il cambio.

**L'aggiornamento si vede dentro RdpManager**
- Quando una nuova versione è pronta non si apre più una finestra a parte: in alto nella finestra di RdpManager compare una striscia «RdpManager X è pronto» con l'icona che saltella, «Cosa c'è di nuovo» e le solite tre scelte (Aggiorna ora, Alla chiusura, Più tardi). Se RdpManager è nell'area di notifica lo dice un fumetto: un clic e la finestra si apre con la striscia già lì.
- «Aggiorna ora» mostra i passi nella stessa striscia: «Preparo l'aggiornamento…», «Chiudo le sessioni…», «Chiudo e installo RdpManager X: si riapre da solo». Se ci sono sessioni aperte la conferma è nella striscia, senza finestre di dialogo.
- Se mentre prepara apri un'altra finestra di RdpManager o il programma si blocca, RdpManager non si chiude: la striscia dice perché e basta premere di nuovo «Aggiorna ora». Lo stesso se la preparazione non finisce entro due minuti. Chiudere RdpManager mentre prepara vuol dire «aggiorna e chiudi»; chiudendolo una seconda volta esce subito, senza aggiornare.
- Durante l'installazione, al posto della finestrella con la barra, c'è una finestra con l'aspetto di RdpManager, al posto e della misura di quella appena chiusa e con il tuo tema (chiaro o scuro): «Installo RdpManager X…», poi «Riapro RdpManager…». Non resta sopra alle altre finestre e sparisce quando RdpManager si è riaperto.
- Appena riaperto, una striscia verde dice «Fatto! RdpManager è aggiornato alla X.», con «Cosa c'è di nuovo»; si chiude da sola dopo un po' o con OK. Se l'aggiornamento non riesce, il motivo è in una striscia rossa con «Apri i log», invece che in una finestra di messaggio.
- La striscia «Fatto!» compare già al primo avvio della 1.23.0, e anche quando aggiorni lanciando l'installer a mano. Il resto (la striscia con l'offerta e i passi, la finestra durante l'installazione) si vede dal prossimo aggiornamento: il passaggio alla 1.23.0 lo fa ancora la versione che hai adesso.

## 1.22.1 (04/12/2026)

**PC della VPN: connessioni salvate e nomi**
- «Desktop remoto» dalla plancia di marshmelloVPN apre la connessione che hai salvato per quel PC, con il tuo nome utente e la tua password, anche se l'avevi salvata con il nome del PC (per esempio «PC-FISSO» o «PC-FISSO.lan») invece che con l'indirizzo della VPN.
- I tuoi PC si rinominano dalla Plancia (tasto destro › «Rinomina…» oppure F2): il nome nuovo lo vedono tutti i PC del tuo account e marshmelloVPN. Per i PC degli altri account si sceglie solo il nome da mostrare, come prima.
- La cartella marshmelloVPN segue i nomi nuovi, anche quando il PC viene rinominato da un altro computer, senza perdere credenziali, impostazioni e cronologia.
- Nella Plancia il PC da cui la stai guardando è il primo, «(questo PC)», «In linea · sei qui»: prima poteva risultare scollegato. Desktop remoto e invio file verso sé stesso sono spenti.
- Invio e ricezione di file usano il nome che questo PC ha nella VPN (riconosciuto dal suo indirizzo), non il nome di Windows: funzionano anche se il PC è registrato con un altro nome o è stato rinominato.

## 1.22.0 (04/12/2026)

**RdpManager e marshmelloVPN lavorano insieme**
- Desktop remoto dalla plancia di marshmelloVPN si apre in RdpManager con le credenziali salvate: se il PC è fra le tue connessioni si usano il nome utente e la password che hai salvato, altrimenti si apre lo stesso e Windows te li chiede. Se RdpManager è già aperto si usa quello, anche se è ridotto a icona o nell'area di notifica: niente seconda finestra. Con il PIN impostato, il PC si apre appena lo inserisci.
- Messaggi di testo da marshmelloVPN: si copiano negli appunti. Il testo mandato da un altro PC compare in una finestra «Testo da …» con il pulsante «Copia negli appunti»: non serve accettarlo né salvarlo. Un testo più grande di 64 KB arriva come un file normale.
- Linux: niente di nuovo (i testi arrivano come file normali).

## 1.21.1 (04/12/2026)

**VPN che si spegneva da sola: sistemato**
- Il servizio della VPN integrata riscrive ogni 2 secondi un piccolo file di stato, che RdpManager legge per mostrare se la VPN è collegata (dalla 1.21.0 anche per decidere il passaggio a marshmelloVPN). Se RdpManager lo stava leggendo proprio in quell'istante, Windows rifiutava la sostituzione del file con «Accesso negato»: il servizio si fermava e la VPN restava spenta fino al riavvio del PC. Ora il servizio riprova e, se serve, aspetta il giro dopo, senza fermarsi mai.
- Lo stesso difetto c'era in marshmelloVPN, sistemato nella 2.0.2: aggiornala (si aggiorna da sola dall'icona).
- L'installazione fatta a mano lascia un registro nella cartella temporanea (%TEMP%, «Setup Log … .txt»): se va in errore si vede dove e perché.

## 1.21.0 (04/12/2026)

**La VPN diventa un programma a parte: marshmelloVPN**
- La VPN per Windows ora è il programma **marshmelloVPN**, con una pagina sua: https://github.com/niko9090/marshmelloVPN. Si aggiorna da sola e gli aggiornamenti di RdpManager non la fermano più.
- I PC che usavano la VPN dentro RdpManager passano a marshmelloVPN **da soli**, senza domande, e tengono **lo stesso indirizzo**: RdpManager scarica marshmelloVPN dalla sua pagina ufficiale, controlla che il file sia quello giusto e la installa. Il passaggio parte quando la VPN di prima sta funzionando (di solito entro un quarto d'ora dall'aggiornamento), così marshmelloVPN eredita una configurazione buona. Se qualcosa non va la VPN di prima resta com'era e si riprova il giorno dopo. Alla fine compare l'icona di marshmelloVPN e una riga in basso lo dice.
- Chi vuole farlo subito: *Strumenti › marshmelloVPN (WireGuard)… › Passa a marshmelloVPN* (chiede una volta il permesso di amministratore).
- Nel menu *Strumenti* e nella Plancia: **«Apri marshmelloVPN»** con lo stato della VPN (collegata o no); sui PC senza VPN **«Scarica e installa marshmelloVPN…»** la scarica e la installa dall'interno di RdpManager (barra di avanzamento, controllo che il file sia quello pubblicato, una sola richiesta di amministratore) e poi ne apre l'icona.
- Un file di configurazione `.rdpmconfig` caricato in RdpManager, se marshmelloVPN c'è, passa a lei la parte della VPN.
- Sicurezza: la VPN non gira più da una cartella che l'utente può modificare (marshmelloVPN sta in *Programmi*).
- L'installer di marshmelloVPN non è più allegato alle release di RdpManager: le note rimandano all'ultima release di marshmelloVPN.
- Linux: niente di nuovo, la VPN resta quella di prima.

**VPN che non rispondeva dopo un aggiornamento: sistemato**
- Quando il programma registrava sul server una chiave VPN nuova mentre la VPN era accesa, il tunnel continuava con la vecchia e il server lo ignorava: niente desktop remoto via VPN. Ora la chiave nuova si applica subito alla VPN accesa (senza chiedere il permesso di amministratore).
- Le prove automatiche non toccano più i dati veri del PC (connessioni, profilo VPN): sul PC dove si preparano le versioni una prova sostituiva il profilo VPN, e al primo avvio dopo l'aggiornamento il programma rifaceva le chiavi.
- L'installazione non si annulla più perché la VPN è accesa: l'installer la ferma in un modo che funziona anche senza diritti di amministratore («net stop» veniva rifiutato e i file restavano in uso).
- Linux: dopo una nuova registrazione della chiave il profilo VPN si salva nel suo file anche quando si usa una cartella dei dati diversa da quella predefinita.

**Installazione bloccata nella cartella temporanea («Errore 5: Accesso negato»): sistemato**
- Su alcuni PC un antivirus o un criterio di sicurezza vieta di eseguire programmi dalla cartella temporanea di Windows (%TEMP%). L'installer ci mette una sua parte e si fermava subito con «Impossibile eseguire un file nella cartella temporanea… Errore 5: Accesso negato».
- Ora ogni installer avviato da RdpManager usa una cartella temporanea sua, accanto al file scaricato, e la cancella alla fine. Vale per gli aggiornamenti di RdpManager, per «Scarica e installa marshmelloVPN…» e per il passaggio a marshmelloVPN, anche quando serve il permesso di amministratore.
- «Scarica e installa marshmelloVPN…» non scarica più nella cartella temporanea, ma nella cartella di RdpManager (%LOCALAPPDATA%\RdpManager).
- Se un installer non riesce nemmeno a partire, il messaggio lo dice e spiega la causa più probabile, invece di indicare solo un codice d'errore.
- I PC che già si bloccavano devono installare questa versione a mano una volta: l'aggiornamento automatico lo fa ancora la versione installata, che non ha la correzione. Dalla versione successiva gli aggiornamenti funzionano da soli.

## 1.20.2 (03/12/2026)

**Cartelle e connessioni doppie sistemate**
- Niente più connessioni doppie dalla sincronizzazione: lo stesso PC aggiunto su due computer (uno con nome utente e password, l'altro senza) resta una sola connessione, che prende le credenziali mancanti dall'altra.
- Le cartelle si spostano ovunque: dentro un'altra cartella o di nuovo in cima all'elenco, trascinandole o con il nuovo «Sposta in…» del tasto destro (scelta «(nessuna cartella, in cima)»). Se nella destinazione c'è già una cartella con lo stesso nome le due si uniscono, senza doppioni.
- Prima di spostare una cartella con il trascinamento il programma chiede conferma, e mostra dove la stai lasciando; dove non si può lasciare compare il cursore di divieto. Prima bastava un piccolo trascinamento per mettere una cartella dentro un'altra senza accorgersene.
- Spostare cartelle non dà più errori; se uno spostamento non si può fare (per esempio dentro sé stessa) lo dice.
- Una «/» nel nome di una cartella rinominata diventa un trattino, invece di creare una cartella dentro l'altra.
- Linux: stesse correzioni (conferma, ritorno in cima trascinando su uno spazio vuoto, «Sposta in una cartella…» anche per le cartelle).
- Tolto dal server della VPN un PC di prova («e2e-pc-…») che compariva nella Plancia e nella cartella marshmelloVPN; le prove automatiche non ne lasciano più.

## 1.20.1 (01/12/2026)

**Schermi gestiti per connessione, a schermo intero vero**
- Gli schermi si scelgono per **ogni connessione**: un solo schermo (nella scheda), tutti gli schermi oppure solo quelli spuntati. Con più schermi la sessione si apre direttamente a **schermo intero vero**, come mstsc: il PC remoto vede un monitor per ogni schermo, con la sua barra delle applicazioni. Non è più una finestra allargata.
- Il pulsante **«Schermi»** in alto a destra e nella barra della sessione agisce sulla connessione aperta (o su quella scelta nell'elenco): dice cosa usa («Schermi: 1», «Schermi: tutti (2)», «Schermi: 1 e 2»), ha una voce per ogni schermo da spuntare e «Vai a schermo intero». Cambiando la scelta la sessione aperta si riconnette e rientra a schermo intero.
- F11, «Schermo intero» e il pulsante ⧉ della barra a schermo intero portano la sessione su più schermi allo schermo intero vero. Uscendo dalla barra in alto della sessione, la sessione resta nella scheda (rimpicciolita) finché non chiedi di nuovo lo schermo intero; le riconnessioni automatiche lo conservano.
- Tolta l'estensione della finestra del programma su tutti gli schermi (voce, Maiusc+F11 e impostazione della 1.20.0).
- Finestra della connessione: le scelte ora dicono «a schermo intero» e la frase sotto il disegno dice quanti monitor vede il PC remoto.
- Linux: stesso menu «Schermi» per connessione, con gli schermi da spuntare uno per uno; se la sessione è aperta chiede se riconnetterla. Tolta l'estensione della finestra. FreeRDP apre a schermo intero con i monitor separati (`/multimon`).
- Pubblicazione più robusta: il componente dell'AppImage per Linux si scarica una volta e resta sul PC.

## 1.20.0 (01/12/2026)

**Più schermi ben visibili e programma esteso su tutti gli schermi**
- Nuovo pulsante **«Schermi»** in alto a destra nella finestra principale (con il numero degli schermi collegati) e nella barra di ogni sessione, subito dopo «Schermo intero». Dentro: «Estendi il programma su tutti gli schermi», la scelta rapida degli schermi della connessione (un solo schermo, tutti, scegli quali) e i monitor per lo schermo intero.
- **Estendi su tutti gli schermi** (anche *Visualizza › Estendi su tutti gli schermi*, Maiusc+F11, e un pulsante nella barra a schermo intero): la finestra del programma copre tutti gli schermi, a schermo intero anche le barre delle applicazioni, e la sessione remota si allarga con lei senza riconnettere. La scelta resta salvata su questo PC; con un solo schermo la voce è spenta e dice perché, e scollegando uno schermo la finestra torna com'era.
- **Schermo intero su più schermi (come mstsc)**, dal menu «Schermi» della sessione: il PC remoto vede ogni schermo come un monitor suo, con la barra delle applicazioni e le finestre ingrandite sul singolo schermo. Se la connessione era partita su uno schermo solo, la sessione si riconnette e poi entra a schermo intero da sola.
- **Finestra della connessione rifatta**: riquadri con titolo, su due colonne. A sinistra Connessione, Accesso, Elenco e altro; a destra **Schermi** in cima, con una striscia colorata, poi Immagine e Risorse. Gli schermi si vedono in un disegno in proporzione: quelli usati dalla sessione sono colorati e si scelgono anche cliccandoli. Sotto il disegno una frase dice cosa succederà (es. «si estende sugli schermi 1 e 2: 4480×1440»), e ogni scelta ha una spiegazione. Campi allineati, etichette uguali, tema chiaro e scuro. Sugli schermi piccoli diventa una colonna sola, con «Schermi» subito dopo «Connessione».
- Linux: stessa finestra della connessione a riquadri con «Schermi» in evidenza e menu «Schermi» in alto con «Estendi su tutti gli schermi» e la scelta rapida per la connessione. Con più schermi FreeRDP apre la sua finestra a schermo intero (`/multimon`).

## 1.19.10 (26/11/2026)

**Nomi della Plancia sincronizzati e visibili nella sessione**
- Il nome dato a un PC nella Plancia ora è il nome della sua connessione nella cartella marshmelloVPN: si sincronizza con tutti gli altri PC dell'account e si vede nell'elenco delle connessioni, nelle schede e nella barra della sessione remota (su Windows anche nelle schede già aperte).
- Aprendo un PC dalla Plancia si usa la connessione della cartella marshmelloVPN, con il nome scelto.
- Rinominare la connessione dall'elenco cambia anche il nome nella Plancia.
- I nomi dati con la 1.19.9, salvati solo su un PC, passano da soli nella cartella sincronizzata alla prima apertura della Plancia.

## 1.19.9 (26/11/2026)

**Plancia marshmelloVPN rinnovata**
- La Plancia ora è un menu principale, «Plancia», subito prima di «Aiuto»: si apre con un clic (non è più dentro Strumenti). Vale su Windows e su Linux.
- Ogni PC si può rinominare con il nome che preferisci («Rinomina…», F2 o tasto destro); il nome vero del PC resta visibile accanto. Lasciando il nome vuoto, o con «Torna al nome originale», torna quello del PC. I nomi restano salvati su questo computer.
- In cima il riepilogo «N di M PC in linea» e una casella di ricerca per nome, IP o proprietario.
- Cerchio verde o grigio per lo stato, «In linea» / «Non in linea», PC non in linea in grigio; menu col tasto destro con apri, rinomina, invia file e copia l'IP.

## 1.19.8 (26/11/2026)

**Linux: finestra che spiega gli errori di connessione**
- Quando una connessione si chiude con un errore si apre una finestra con il codice, cosa significa e cosa fare, più il dettaglio tecnico di FreeRDP (con «Copia dettagli»). Ad esempio il codice 147 vuol dire che il PC remoto non risponde sulla porta del desktop remoto: è spento, non è collegato alla VPN o un firewall lo blocca.
- Le chiusure normali (disconnessione dell'utente, sessione chiusa dal PC remoto) non aprono la finestra.

## 1.19.7 (26/11/2026)

**Linux: i PC della VPN ora si aprono anche senza password salvata**
- Linux: le connessioni ai PC della VPN si chiudevano subito con «codice 159». La rete funzionava: il codice vuol dire che a FreeRDP mancavano utente e password. Succede per i PC della cartella marshmelloVPN senza password salvata e per le password salvate su Windows, che su Linux non si possono leggere. Windows in questi casi chiede le credenziali da sé, FreeRDP no.
- Ora l'app chiede utente e password (anche dopo una password errata) e riprova subito; con «Ricorda per questo PC» le salva nella connessione.

## 1.19.6 (26/11/2026)

**Aggiornamento che non si installava più**
- Windows: se un aggiornamento falliva (file del programma ancora in uso), RdpManager si riapriva dalla copia di riserva e da lì ogni aggiornamento successivo risultava fallito («dopo l'installazione la versione è … invece di …»). Ora, anche dalla copia di riserva, si aggiorna la cartella installata vera.
- Windows: prima di avviare l'installer (e prima di rimettere la versione precedente) il programma di aggiornamento aspetta fino a un minuto che nessun processo, di qualunque sessione, usi i file del programma, riprova a fermare il servizio della VPN e scrive nel log chi li teneva in uso.

## 1.19.5 (26/11/2026)

**Cartella marshmelloVPN completa su tutti i PC**
- Nella cartella marshmelloVPN ora compaiono sempre tutti i PC della VPN. Prima ogni PC toglieva sé stesso dalla cartella, ma la cartella è sincronizzata: l'ultimo PC che sincronizzava spariva dalla cartella di tutti gli altri, e quindi non si riusciva a raggiungerlo. Ora compare anche il PC su cui si sta lavorando.

## 1.19.4 (25/11/2026)

**Aspetto più curato**
- Windows: colori e spaziature raccolti in un solo tema, con un colore d'accento e testi leggibili (contrasto adeguato) sia nel tema chiaro sia in quello scuro.
- Menu e barre degli strumenti piatti con evidenziazione arrotondata; nel tema scuro liste, caselle di testo e barre di scorrimento scure, e il pulsante principale delle finestre in evidenza.
- Elenco delle connessioni con le frecce al posto delle linee tratteggiate, barra di stato più ordinata, sezione scelta delle Impostazioni in stile Windows 11.
- La scritta «In connessione» nella barra della sessione ora si legge bene anche nel tema chiaro.
- Linux: stessi colori di Windows e menu con evidenziazione morbida.

## 1.19.3 (25/11/2026)

**VPN: il tunnel si riprende da solo**
- Windows: se la VPN smette di rispondere (router riavviato, interruzione di linea, rete cambiata) il servizio la ricrea da solo entro circa 3 minuti, con una porta nuova e scegliendo di nuovo tra indirizzo LAN e pubblico. Prima, dopo un'interruzione, il PC restava fuori dalla VPN finché non si riavviava.
- Windows e Linux: i PC registrati prima chiedono al server l'indirizzo LAN della VPN; nella rete del server si collegano direttamente al NAS invece di passare dal router (il FRITZ!Box perdeva la strada di ritorno).
- Linux: il file per wg-quick e NetworkManager non contiene più la riga «LanEndpoint», che li faceva rifiutare la configurazione; nella LAN del server si usa l'indirizzo LAN.

## 1.19.2 (25/11/2026)

**Chiusura con la X e attesa della connessione**
- Windows: chiudendo con la X il programma resta di nuovo come icona accanto all'orologio anche per chi aveva una vecchia impostazione salvata (la correzione si applica una sola volta ai file salvati prima). La scelta resta modificabile nelle Impostazioni; «Esci» dal menu dell'icona chiude davvero.
- Mentre si apre un desktop remoto compare al centro la scritta «Connessione in corso…», che sparisce a connessione pronta.

## 1.19.1 (2026-11-24)

**VPN: ora si vedono i PC delle altre reti**
- Nella cartella «marshmelloVPN» compaiono i PC delle altre reti: lo stesso PC registrato due volte non viene più scartato, compaiono anche i PC aggiunti a mano sul Synology, e il PC stesso non si propone da solo.
- Le copie doppie o triple delle voci «marshmelloVPN» create dalle versioni vecchie vengono unite in una sola per PC, tenendo gli accessi scritti dall'utente.
- La cartella si aggiorna subito dopo l'accensione della VPN; se fallisce riprova presto e scrive il motivo nel registro. La VPN si riaccende da sola se cade.
- La ricerca dei PC in rete propone tutta la rete della VPN.
- «Crea chiavi» con la VPN accesa la riavvia con la chiave nuova; durante la riparazione della chiave non compaiono più PC fantasma. Lo stato del tunnel è più affidabile.
- La finestra di importazione da CSV non si sovrappone più sugli schermi bassi.
- Nota tecnica: il servizio rdpm-sync sul server passa alla 1.2.1 e va ridistribuito sul Synology. Il client marshmelloVPN passa alla 1.8.2.

## 1.19.0 (2026-11-24)

**Più schermi per ogni connessione**
- Nuova sezione «Schermi» in ogni connessione, con tre scelte: un solo schermo, tutti gli schermi, oppure scegli quali. C'è anche l'elenco degli schermi collegati (Windows e Linux).
- Le connessioni che avevano «Usa tutti i monitor» passano da sole a «tutti gli schermi».
- Windows: la sessione incorporata a schermo intero usa davvero più schermi.
- Linux: FreeRDP riceve `/monitors`.
- Gli schermi scelti si ritrovano per nome, anche se cambia l'ordine di collegamento.
- Su schermi piccoli la ricerca dei PC in rete ora scorre invece di coprire i pulsanti con il riquadro VPN, e nell'importazione da CSV il riepilogo va a capo invece di uscire dal bordo.

## 1.18.1 (2026-11-24)

**VPN più affidabile**
- La finestra della rete ora scrive «VPN non collegata» se il server non ha mai risposto (prima diceva «COLLEGATA» appena l'adattatore era acceso).
- Se il PC è nella stessa rete del Synology, la VPN prova anche l'indirizzo interno del server.
- «Crea chiavi» ora registra la chiave nuova sul server mantenendo lo stesso indirizzo VPN; se il server rifiuta, restano le chiavi di prima.
- Se la VPN resta senza risposta, RdpManager si registra di nuovo da solo, una volta (Windows e Linux; su Linux serve poter leggere `wg show`).

## 1.18.0 (2026-11-24)

**Linux a schermo intero, cartella automatica della VPN e chiusura con la X**
- Linux: la sessione a schermo intero riempie davvero lo schermo; il ricollegamento riparte con la dimensione attuale della finestra.
- Nuova cartella automatica «marshmelloVPN»: una connessione per ogni PC della rete VPN, con gli accessi ripresi dalle connessioni salvate se è lo stesso PC.
- Cartella «marshmelloVPN», correzioni: i nomi ripetuti non creano più ambiguità, le connessioni gemelle tengono gli accessi inseriti dall'utente, non si prendono più accessi da connessioni che passano da un gateway, e gli errori durante l'aggiornamento della cartella sono gestiti.
- Chiusura con la X: su Windows e su Linux il programma resta in esecuzione nell'area di notifica (o ridotto a icona se l'area non c'è), con un avviso la prima volta. La VPN integrata si spegne quando si esce davvero dal programma.
- Nota tecnica: le prove dell'interfaccia ora hanno un limite di tempo.
- Nota tecnica: le compilazioni con un RID esplicito (`-r linux-x64`) ripristinano i pacchetti in `obj/rid-<RID>/`, così non si scontrano più con `dotnet test` lanciato insieme (errore NuGet «Impossibile creare un file, se il file esiste già»).

## 1.17.0 (2026-11-23)

**Linux più completo e plancia di gestione della VPN: marshmelloVPN**
- Linux: l'aggiornamento automatico ora si vede, con l'avanzamento e l'esito in una finestra; gli errori non restano più muti.
- Linux: i cerchi di stato diventano verdi quando la connessione è attiva.
- Linux: grafica e colori uguali alla versione Windows (anche i colori di stato e le icone delle risorse condivise).
- Linux: quando si ridimensiona la finestra, la sessione remota segue la scheda con più calma e riprova se serve.
- WireGuard si installa direttamente dal programma (Linux), e la VPN si collega da sola all'avvio e al ricollegamento. Su Windows, se rifiuti la richiesta di amministratore all'avvio, il programma non la ripropone finché non colleghi la VPN a mano.
- Nuova plancia di gestione della VPN, sia come pagina web con accesso sia dentro RdpManager (Windows e Linux): mostra i PC della rete e si aggiorna da sola ogni 30 secondi.
- Scambio di file fra i PC: su Windows e Linux c'è «Invia file…». Il programma controlla i file in arrivo e chiede se accettarli o rifiutarli, e in quale cartella salvarli.
- All'installazione si sceglie se usare RdpManager come client RDP o come gestore della VPN (la scelta si cambia anche dalle Impostazioni).
- La ricerca delle reti funziona anche attraverso la VPN: in alto mostra se la VPN è collegata, con IP e rete, e propone la rete della VPN.
- Nei testi visibili la VPN si chiama «marshmelloVPN». Aggiornando l'installer della VPN, la vecchia voce «RdpManager VPN» sparisce dal menu Start.

## 1.16.2 (2026-11-18)

**Sincronizzazione fra PC: niente più connessioni sovrascritte**
- La 1.16.1 sistemava i doppioni dentro un solo elenco; la 1.16.2 corregge la sincronizzazione fra PC.
- Due connessioni nuove create su PC diversi con lo stesso codice interno non si sovrascrivono più: il codice in collisione viene rigenerato.
- Due connessioni con lo stesso indirizzo ma gateway diversi non vengono più prese per la stessa: il gateway ora conta nel confronto.

## 1.16.1 (2026-11-18)

**Due connessioni diverse non aprono più lo stesso PC**
- Corretto il problema per cui due connessioni diverse aprivano lo stesso PC: i codici interni delle connessioni duplicati o vuoti vengono ora rigenerati al caricamento e nella sincronizzazione.
- L'importazione non salta più una connessione con lo stesso codice ma computer diverso.

## 1.16.0 (2026-11-14)

**Linux: aggiornamenti automatici e aspetto come su Windows**
- Linux: aggiornamento automatico vero. L'app riconosce se è installata da .deb, .rpm o AppImage, scarica il file giusto, verifica lo SHA256, installa (con la password di sistema per deb e rpm) e si riavvia; se non si può, apre la pagina della release.
- Linux: finestra principale allineata a Windows (colori, caratteri, barra laterale con Preferiti e Recenti, icone, schede, menu, barra di stato, titolo, icona dell'app).
- Linux: Impostazioni e finestre di dialogo allineate a Windows (stesse 8 pagine, opzioni dello schermo intero, ordine dei pulsanti, modifica connessione).
- Nota: dalla 1.16.0 gli aggiornamenti su Linux arrivano da soli; la 1.16.0 va installata a mano una volta.

## 1.15.0 (2026-11-13)

**Un solo installatore VPN per tutti i PC da raggiungere**
- Nuovo installatore unico RdpManagerVPN-Setup.exe: si configura col file .rdpmconfig, quindi non serve più un installer diverso per ogni PC.
- L'installatore VPN viene ora allegato a ogni versione su GitHub, insieme al file SHA256SUMS per controllarne l'integrità.
- La prova dell'AppImage su Linux è più stabile: attende che lo schermo virtuale (Xvfb) sia pronto e, se serve, riprova una volta.
- Dipendenze dei pacchetti .rpm e .deb corrette.

## 1.14.4 (2026-11-13)

**Pacchetti Linux: installazione più affidabile**
- Il .deb si installa con doppio clic dal Gestore applicazioni: il pacchetto è conforme (lintian) e dichiara le dipendenze (libc6, freerdp, ...).
- Il .rpm dichiara tutte le dipendenze del runtime; su Fedora 45 richiede OpenSSL 3, quindi non compare più «No usable version of libssl».
- L'AppImage parte anche su sistemi minimi.
- La costruzione dei pacchetti Linux è più robusta.
- Nuove prove automatiche per .deb (anche grafico), .rpm e AppImage.
- Su Windows non cambia niente.

## 1.14.3 (2026-11-12)

**Correzione dell'aggiornamento automatico che tornava alla versione precedente**
- Durante l'aggiornamento automatico l'installer ora chiude da solo il programma rimasto aperto (dopo 60 secondi, solo quello della cartella installata) e riprova a fermare la VPN, così l'aggiornamento non torna più alla versione precedente.
- Se hai la 1.13.0 o precedente e l'aggiornamento torna indietro: spegni la VPN, chiudi RdpManager e lancia a mano RdpManager-Setup-1.14.3.exe scaricato da GitHub.
- I registri sono in %LOCALAPPDATA%\RdpManager\logs (aggiornamento.log, setup-*.log).
- Su Linux non cambia niente.

## 1.14.2 (2026-11-12)

**Correzione dell'aggiornamento bloccato dalla copia di riserva**
- L'aggiornamento dal programma si bloccava con "Non riesco a preparare la copia di riserva… Access to the path 'Accessibility.dll' is denied". Ora la VPN viene spenta prima di preparare la copia di riserva, la copia legge anche i file in uso, toglie la sola lettura e, se la copia vecchia è ancora occupata, ne crea una nuova invece di fermarsi.
- Vale dagli aggiornamenti successivi a questa versione: per passare alla 1.14.2 da una versione che dà quell'errore, lanciare a mano RdpManager-Setup-1.14.2.exe (spegne da solo la VPN).
- Su Linux non cambia niente.

## 1.14.1 (2026-11-12)

**Correzione dell'aggiornamento con la VPN accesa**
- L'aggiornamento falliva e tornava alla versione precedente se la VPN era accesa. Ora l'installazione ferma prima il servizio VPN di Windows (RdpManagerVpn), sia dall'aggiornamento automatico sia con l'installer lanciato a mano.
- Dopo l'aggiornamento la VPN va riaccesa dal programma.
- Su Linux non cambia niente.

## 1.14.0 (2026-11-11)

**File di configurazione unico (.rdpmconfig)**
- Un solo file contiene server di sincronizzazione, codice di registrazione e VPN. Si carica con un pulsante o con un doppio clic sul file, su Windows e Linux, senza riempire campi a mano. I campi manuali restano in «Avanzate».
- L'installer di Windows e i pacchetti Linux associano il tipo di file .rdpmconfig al programma, così il doppio clic lo apre.
- Il file si crea con uno script (scripts/new-client-config.ps1) o con il nuovo comando del server rdpm-sync export-client-config.

**Finestre e dialoghi più ordinati (Windows e Linux)**
- Le tendine pensate per il dito non si accavallano più.
- Le finestre non sono più grandi dello schermo: si centrano e restano dentro lo schermo.
- La finestra degli aggiornamenti non finisce più in un angolo.
- Su Linux le misure fisse sono sostituite da misure che si adattano alla finestra.

**Per chi sviluppa**
- Nuove prove per il file di configurazione e per la disposizione delle finestre.

## 1.13.0 (2026-11-11)

**Programma Linux alla pari con Windows**
- Il programma per Linux ora ha le stesse funzioni della versione Windows: menu completo, selezione multipla, impostazioni delle cartelle, ricerca rapida, verifica dei PC raggiungibili, accensione a distanza e ricerca dei PC in rete.
- Importa ed esporta file .rdp, .rdpm e CSV, testi rapidi, cronologia delle sessioni, PIN e blocco del programma.
- Schede e finestre: sessione staccabile in una finestra, vista affiancata, schermo intero con barra, scelta del monitor, spazi di lavoro, icona nel vassoio e scorciatoia globale, funzioni per il tocco.
- Avviso sul certificato del server con scelta «fidati / rifiuta».
- Account di sincronizzazione, VPN WireGuard e aggiornamenti dal programma, come su Windows. Il confronto funzione per funzione è in docs/linux-parita.md.

**Correzioni**
- Sincronizzazione e VPN su Linux: corretti vari difetti emersi dalla revisione (sincronizzazione più sicura, una sola VPN attiva, gestione dei processi, account e impostazioni).
- Il PIN non si può più aggirare; corretti l'avvio di FreeRDP, alcuni dialoghi e il rilevamento dell'inattività del sistema.
- La chiave della VPN non resta più su disco: il file di configurazione viene cancellato dopo l'importazione.

**Per chi sviluppa**
- Le prove Linux sono più stabili e non usano più servizi veri (shell, VPN, controllo aggiornamenti).

## 1.12.4 (2026-11-10)

**Correzioni**
- Sincronizzazione: risolto l'errore 400. L'indirizzo del server scritto con http:// o senza https:// viene portato da solo a https://server.example.com:8443, e se qualcosa va storto il messaggio d'errore ora è chiaro e in italiano.

**Novità**
- Il campo «codice di registrazione» ora si chiama «Password del server». L'installazione sul Synology passa la password in modo corretto (codificata in base64).
- Nuovo aspetto del programma per Linux.

**Per chi sviluppa**
- Le prove dell'interfaccia non dipendono più dalla dimensione dello schermo.

## 1.12.3 (2026-11-10)

**Correzioni**
- Chiudere le schede o lo schermo intero non fa più chiudere il programma di colpo. Se capita un errore imprevisto, viene scritto in crash.log e il programma resta aperto.
- All'avvio non compare più l'errore della VPN quando il servizio di sincronizzazione viene chiuso.
- Sul server rdpm-sync il limite dei tentativi di registrazione ora conta separatamente per ogni client.
- Se scrivi l'indirizzo del server senza https:// o http://, il programma usa https:// da solo.

## 1.12.2 (2026-11-09)

**Versione corretta**
- Il programma mostrava la versione 1.0.0 dopo l'aggiornamento e continuava a proporre di aggiornare: corretto.
- Il numero di versione ora sta in un solo posto.

## 1.12.1 (2026-11-08)

**VPN senza conferma di amministratore**
- RdpManager non chiede più la conferma di amministratore di Windows quando accendi, spegni o cambi la VPN.
- Le operazioni da amministratore le fanno l'installazione e il servizio VPN.

## 1.12.0 (2026-11-08)

**Impostazioni e menu rifatti**
- Nuove Impostazioni con la navigazione a sezioni a sinistra, titoli e descrizioni per ogni sezione e i pulsanti Salva/Annulla sempre visibili in basso.
- Menu principali riordinati: Importa ed Esporta stanno in sottomenu e un separatore divide le schede dalle sessioni.

**Menu laterale touch**
- Il menu laterale a schermo intero è pensato per il dito: voci grandi (48 px) con icona ed etichetta, intestazioni di gruppo, voce attiva ben evidente, scorrimento col dito, pulsante Chiudi e linguetta più grande.

**RdpManager per Linux**
- Nuovo programma Linux a schede, con albero delle connessioni, ricerca, profili e impostazioni; le sessioni usano FreeRDP.
- Pacchetti per Ubuntu/Debian/Mint (.deb), Fedora/openSUSE (.rpm) e AppImage (senza installazione), tutti x86_64; serve FreeRDP.

## 1.11.2 (2026-11-07)

**Schermo intero corretto (Surface, modalità tocco)**
- Correzione: a schermo intero con ridimensionamento alto la parte alta non resta più nascosta o fuori vista, perché la misura delle linguette viene riletta a ogni layout.
- Il menu a sinistra non lascia più immagini doppie: dopo l'entrata e l'uscita dallo schermo intero e dopo un cambio di DPI la finestra viene ridisegnata tutta.

## 1.11.1 (2026-11-06)

**Chiusura che non si blocca più**
- Correzione: alla chiusura la finestra poteva diventare bianca e restare ferma (bisognava terminare il programma da Gestione attività).
- Le sessioni si scollegano in ordine, aspettando al massimo 3 secondi; l'uscita è garantita entro 8 secondi anche se qualcosa si blocca.
- Durante lo spegnimento o il riavvio di Windows la chiusura non viene mai bloccata (niente «RdpManager impedisce l'arresto»).
- Un secondo clic sulla X (o «Esci» dall'area di notifica) durante la chiusura viene ignorato.
- «Aggiorna ora»: il programma di aggiornamento parte prima di scollegare le sessioni.
- Sincronizzazione e VPN automatica in corso si interrompono alla chiusura; le sessioni mai partite risultano «Disconnesse».
- Le novità della 1.11.0 (registrazione semplificata, icona nuova, dati personali fuori dal repository) restano valide, vedi sotto.

## 1.11.0

**Icona nuova**
- Nuova icona dell'app: finestre, collegamenti e installer.

**Dati personali fuori dal repository**
- Server, endpoint VPN e altri dati di installazione stanno in `config/locale.json` (ignorato da git); nel repository
  restano segnaposto neutri e l'app non ha più un server predefinito.

**Registrazione più semplice (niente più «chiave di amministrazione»)**
- «Registrati» non chiede più `RDPM_SYNC_ADMIN_KEY`: usa il codice di registrazione del server (un codice d'invito) o
  nessun codice se la registrazione è aperta. Se serve e manca, l'app lo chiede («Codice di registrazione (te lo dà chi gestisce il server)»).
- Nuovo file di configurazione `rdpmanager-config.json` (server, codice di registrazione, endpoint VPN): pulsante
  **Importa configurazione…** nel dialogo dell'account; l'app lo carica da sola se è accanto all'eseguibile o in `%APPDATA%\RdpManager`.
- Server: `server/crea-config-client.ps1` crea il file da `config/locale.json` (nuovo campo `codiceRegistrazione`);
  il deploy sul Synology imposta `RDPM_SYNC_REGISTRATION_CODE` con quel valore.

## 1.10.0

**Finestra principale più comoda col dito (modalità tocco)**
- Nuova **modalità tocco**: automatica se il PC ha uno schermo touch, oppure da *Impostazioni › Generale › Modalità tocco*
  (Automatica / Sempre attiva / Spenta). Col mouse non cambia nulla: le misure di prima (bersagli da 40 px) restano.
- Elenco connessioni: righe alte (52 px logici); **trascinando col dito l'elenco scorre** senza dover prendere la barra sottile
  (il trascinamento che sposta le connessioni nelle cartelle resta al mouse); un tocco su una cartella la apre o la chiude.
- Schede delle sessioni: larghe e alte, su più righe invece delle freccine, con una **X grande e lontana dal bordo** per chiuderle;
  scorrendo il dito sulla riga delle schede si passa alla successiva o alla precedente. Il tocco prolungato apre i menu come il tasto destro.
- Menu, barre degli strumenti e pulsanti della barra laterale da 48 px logici; toccando la casella di ricerca col dito si apre la tastiera su schermo.
- Vista d'insieme (Panoramica): pulsante **Chiudi** grande in alto a destra (col dito non c'è Esc).

**Login e sincronizzazione dopo un riavvio del Synology**
- Server: dopo un riavvio del NAS `wireguard` e `rdpm-sync` restavano spenti (Docker partiva prima di `/dev/net/tun`)
  e il proxy rispondeva 502 a tutti: nessun login, sincronizzazione o VPN. Ora lo script di avvio
  `S99rdpm-avvio.sh`, installato dal deploy, li riaccende da solo e controlla `/health`.
- RdpManager: con 502/504 dal proxy l'app non dice più «Errore del server (502)», ma «il server è spento o si sta
  riavviando»; la sincronizzazione automatica lo tratta come la VPN spenta (lavora in locale e riprova).

**Dito dentro la sessione remota**
- Nuova opzione (Impostazioni › Generale › «Dito dentro la sessione remota», o pulsante «Tocco: …» nella barra della
  sessione): il tocco passato al PC remoto (si prova ad accendere l'ingresso touch del controllo RDP, dalla prossima
  connessione) oppure il dito che fa da mouse: tocco = clic, doppio tocco = doppio clic, pressione lunga = clic destro,
  trascinare = trascinare, due dita su e giù = rotella.
- Risoluzione fissa su uno schermo più piccolo (tablet piccolo o ruotato): la sessione si adatta allo schermo (zoom) invece di
  uscire dai bordi.
- Barra della sessione e barra a schermo intero con pulsanti alti almeno 48 px (scalati): Ctrl+Alt+Canc, Esc, Win, «Clic
  destro» (il prossimo tocco), Tastiera su schermo. Le azioni nuove sono anche nella sezione «Azioni sulla sessione» della barra a
  schermo intero, insieme a «Nascondi la barra».
- A schermo intero, su uno schermo a tocco, con la barra nascosta compare una linguetta sul bordo per richiamarla col dito.

**Gesti a più dita dentro la sessione** (con il dito che fa da mouse)
- Due dita: tocco breve = clic destro nel punto medio; scorrimento = rotella; **pizzico = zoom** (Ctrl+rotella verso il PC remoto).
- Tre dita: scorrimento a sinistra/destra = scheda di sessione precedente/successiva in RdpManager; scorrimento in su/giù =
  mostra/nascondi la barra comandi; **tocco = Alt+Tab** sul PC remoto.
- Quattro dita: scorrimento giù = Win+D (mostra il desktop), su = Win+Tab, sul PC remoto.
- Il numero di dita è quello appoggiato entro 250 ms dal primo; un dito che arriva dopo non cambia il gesto già cominciato.
  Le associazioni gesto → azione sono in un'unica tabella (`TouchGestureMap`).

**Gesti a più dita configurabili**
- Nuova sezione *Impostazioni › Generale › «Gesti a più dita»*: per ognuno degli otto gesti (tocco a due e tre dita, tre dita
  a sinistra/destra/su/giù, quattro dita su/giù) si sceglie l'azione da un elenco (clic destro, clic sinistro, Alt+Tab, Win+D,
  Win+Tab, scheda precedente/successiva, mostra/nascondi la barra) oppure «Spento». «Ripristina predefiniti» rimette il
  comportamento di prima, che resta quello di partenza anche per chi aggiorna (nessuna impostazione da rifare).
- La scelta vale per questo PC (come la modalità tocco): non si esporta nei file `.rdpm`.
- Nella finestra principale, fuori dalla sessione, su uno schermo touch (modalità tocco attiva): tre dita a sinistra/destra
  cambiano scheda, se il gesto è attivo nella mappa (stesso filtro dei messaggi WM_POINTER della sessione, che non consuma il dito).
- Cambia: due dita ferme e fugaci (sotto i 350 ms) ora fanno clic destro; prima non facevano nulla.

## 1.9.0

**VPN automatica e registrazione dall'app** (`rdpm-sync` 1.1.0)
- Il server `rdpm-sync` diventa anche il registro della VPN: `POST /v1/vpn/devices` (nome del PC + chiave pubblica
  generata dal PC) assegna il primo IP libero in 10.66.0.0/24, salva il peer, lo scrive in `wg0.conf` (blocco gestito) e lo
  applica al tunnel in esecuzione con `wg set`, senza riavvio; risponde con i dati del profilo. Idempotente; ogni utente vede
  e toglie solo i propri PC (`GET`/`DELETE /v1/vpn/devices`). Niente più `aggiungi-pc.sh` sul Synology.
- Nuovo `POST /v1/register`: registrazione dall'app senza chiave di amministrazione (aperta o con codice di registrazione).
- RdpManager: **Registrati** nella finestra dell'account; dopo accesso o registrazione, se la VPN non ha profilo, crea le
  chiavi, chiede il profilo al server e accende il tunnel da solo. Nessun indirizzo predefinito: lo scrive l'utente (esempio: `https://vpn.example.com:8443`)
  (proxy inverso HTTPS di DSM); la messa in opera è in `server/rdpm-sync/LEGGIMI.md`.

## 1.8.0

Versione che riunisce VPN WireGuard integrata, account con sincronizzazione, gruppi e uso col tocco. (La 1.7.0 è stata saltata di proposito: il lavoro del ramo «1.7.0 Core» non è ancora in questa versione.)

**Server di sincronizzazione con account (`server/rdpm-sync`)** — «stesso login = stesse cose»
- Nuovo piccolo server (ASP.NET Core, .NET 8, SQLite) da ospitare sul Synology con Docker/Container Manager,
  raggiungibile da LAN o VPN WireGuard: account con login (password derivata dal cliente, hash PBKDF2 con sale
  sul server), token a scadenza e revocabili, limite ai tentativi di login, un documento per account con
  `ETag`/`If-Match` (409 se un altro PC ha salvato prima).
- Il documento è un `.rdpm` cifrato **dal cliente** (PBKDF2-SHA256 600000 + HKDF + AES-256-GCM): il server non
  vede mai connessioni né password, nemmeno quella dell'account.
- Contratto per il cliente in `docs/sync-server-api.md`; avvio e primo account in `server/rdpm-sync/LEGGIMI.md`.
  Il cliente è descritto qui sotto.

**Account di sincronizzazione in RdpManager** — stesso login = stesse connessioni, cartelle e profili su ogni PC
- Nuova voce **Strumenti › Account e sincronizzazione…**: indirizzo del server (predefinito `http://10.66.0.1:8787`,
  il server sul Synology visto dalla VPN), nome utente e password; **Accedi**, **Crea account…** (serve la chiave di
  amministrazione del server), **Sincronizza ora**, **Esci dall'account**. Lo stato mostra l'ultima sincronizzazione.
- Sincronizzano connessioni (con le password), cartelle, profili di credenziali, testi rapidi e impostazioni delle
  cartelle; non le impostazioni dell'app né gli spazi di lavoro. Le cancellazioni passano da un PC all'altro; se la
  stessa voce cambia su due PC vince quella di questo PC. Al primo collegamento si uniscono gli elenchi senza cancellare.
- Il documento è cifrato sul PC con la password dell'account (stessa derivazione dei vettori di prova del server):
  se si perde la password i dati sul server non si recuperano. Password e token sono salvati solo con DPAPI.
- Automatica: all'avvio, 4 secondi dopo una modifica e ogni 5 minuti, in background. Se il server non è raggiungibile
  (VPN spenta) compare un solo avviso discreto nella barra di stato e si lavora in locale; le modifiche partono al ritorno.
- Se un altro PC ha salvato nel frattempo (409) il programma rilegge, unisce e rimanda da solo.

**Si usa anche col dito e senza tastiera, su schermi piccoli (per esempio 1366x912 al 150%)**
- Bersagli di almeno 40 px logici: pulsanti, caselle, righe degli elenchi, linguette, voci dei menu, barra della
  sessione e pulsanti della barra a schermo intero.
- In fondo alla **barra laterale** (che resta a sinistra: niente in alto) ci sono i pulsanti **Collega**,
  **Scollega**, **Precedente**, **Successiva**, **Schermo intero** e **Tastiera**: le azioni principali senza
  tasto destro né scorciatoie.
- **Tieni premuto** su una connessione o su una scheda al posto del clic destro.
- **Tastiera su schermo** (TabTip, altrimenti osk.exe): pulsante «Tastiera» nella barra della sessione, nella
  barra a schermo intero e nel menu Sessione; i tasti vanno alla sessione visibile.
- I dialoghi non sono mai più grandi dell'area di lavoro: il modulo di modifica della connessione scorre con
  OK e Annulla sempre visibili, le impostazioni hanno le pagine che scorrono, la finestra principale rientra
  nello schermo. Scalano con i dpi del monitor.

**VPN WireGuard integrata (al posto di Tailscale)**
- «Strumenti → VPN (WireGuard)…»: crea le chiavi (la privata resta cifrata con DPAPI), mostra la chiave pubblica e il
  frammento `[Peer]` da aggiungere al server (vpn.example.com:51820, rete 10.66.0.0/24), accende e spegne il tunnel.
- Il tunnel usa direttamente il driver **wireguard-nt**: `wireguard.dll` ufficiale (versione 1.1, firmata WireGuard LLC) è
  inclusa nel programma e nell'installer, senza altre DLL né installazioni separate (`tunnel.dll` non serve più).
  Un servizio Windows fornito da RdpManager.exe stesso tiene su il tunnel, con indirizzo e rotte; si installa con
  una conferma UAC la prima volta, poi accendere e spegnere non la chiedono più. Lo stato mostra l'ultimo contatto col server.
  Non ancora provato con il driver vero su un PC (solo prove automatiche sulle strutture e sui comandi).

**Gruppi (cartelle) con impostazioni ereditate**
- Le impostazioni di cartella (profilo di credenziali, risoluzione) passano alle connessioni e alle cartelle contenute;
  le cartelle si spostano anche trascinandole; tutto resta nel salvataggio e nel file `.rdpm`.

**Correzioni**
- Con la password salvata, la finestra «Sicurezza di Windows» che chiedeva di nuovo le credenziali non compare più:
  la richiesta di credenziali di Windows viene vietata a ogni connessione.
- Esportazione `.rdpm`: se alcune password salvate non sono leggibili da questo PC (e quindi non entrano nel file) lo
  dice con un avviso, nel dialogo e nel riepilogo.

**Server WireGuard su Synology**
- Pacchetto in `server/` (Docker, wireguard-go, script per creare, elencare e togliere i profili dei client) e guida
  passo per passo per DSM 7.1; il server di sincronizzazione sta sulla rete 10.66.0.0/24 della VPN.

## 1.6.1

**Aggiornamento automatico con le sessioni aperte, corretto**
- Prima, con «Aggiorna ora» e delle sessioni connesse, l'installer partiva mentre RdpManager stava ancora
  chiudendo le connessioni: trovava i file in uso e l'aggiornamento poteva fallire in silenzio, senza
  riaprire l'app.
- Ora «Aggiorna ora» **salva le sessioni aperte**, le **disconnette in ordine** (senza riconnessioni
  automatiche) e chiude l'app. Prima di chiudersi copia la versione in uso in
  `%LOCALAPPDATA%\RdpManager\update-runner\riserva` e da lì avvia il **programma di aggiornamento**, che:
  aspetta che RdpManager sia davvero chiuso; ricontrolla lo SHA256 dell'installer (**un file non verificato
  non viene mai eseguito**); installa in silenzio scrivendo un **log**
  (`%LOCALAPPDATA%\RdpManager\logs\setup-X.Y.Z-….log`, più `aggiornamento.log` con i passi); controlla il
  codice di uscita e la **versione installata**; riapre RdpManager, che riapre le sessioni di prima.
  Intanto una finestrella dice «Aggiornamento di RdpManager in corso…».
- **Se l'aggiornamento non riesce** (installer fallito o troppo lento, versione sbagliata, file non
  verificato) rimette la **versione precedente** dalla copia di riserva e la riapre con un messaggio che
  spiega cosa è successo e dove sta il log. Senza una copia di riserva completa non installa nulla.
- Anche «Alla chiusura» usa il programma di aggiornamento (senza riaprire l'app se va tutto bene).
- L'installer, quando parte in silenzio, aspetta fino a 60 secondi che `RdpManager.exe` sia chiuso e, se
  resta appeso, lo chiude: così anche l'aggiornamento dalla 1.6.0 (che avvia l'installer direttamente)
  non trova più i file in uso.

## 1.6.0

**Cerca PC in rete** (*Strumenti → Cerca PC in rete…*, o il pulsante «Cerca PC» in cima alla barra laterale)
- Una finestra con tre schede, **Rete locale**, **Tailscale** e **Altre VPN**, che elenca i PC con il Desktop
  remoto acceso. **Non parte niente da solo**: la ricerca comincia solo quando premi «Avvia ricerca» (o
  «Leggi la rete Tailscale»), e si può annullare in ogni momento.
- **Scanner di rete**: prova la porta RDP (3389, o quella che scegli) sulla sottorete di una scheda di rete
  attiva oppure su un intervallo scritto a mano, come `192.168.1.0/24`, `192.168.1.10-192.168.1.50` o
  `192.168.1.10-50`. Apre solo una connessione TCP e la chiude subito, con al massimo 64 tentativi insieme e
  un tempo massimo per indirizzo; i nomi arrivano dal DNS inverso.
- **Limiti**: oltre una rete **/22** (1.024 indirizzi) la ricerca chiede conferma, e non va mai oltre una /16.
  Senza conferma si cercano solo indirizzi **privati** (10.x, 172.16-31.x, 192.168.x), **CGNAT** (100.64-127.x)
  e **link-local** (169.254.x); per un intervallo con indirizzi pubblici l'app chiede conferma prima di
  partire. Se la sottorete di una scheda è più grande di una /22 viene proposta la /24 del tuo indirizzo.
- **Tailscale**: legge `tailscale status --json` (solo lettura, non cambia niente in Tailscale) ed elenca i
  dispositivi della tua rete con nome MagicDNS, IP 100.x, sistema operativo, se sono in linea e se il
  Desktop remoto risponde. Le connessioni usano il nome MagicDNS, che resta valido anche se l'IP cambia.
  Se Tailscale non è installato, è spento o non hai fatto l'accesso, un messaggio chiaro dice cosa fare.
- **Altre VPN**: riconosce le schede di rete di Tailscale, ZeroTier, WireGuard, OpenVPN (anche TAP e DCO) e
  di altre VPN (collegamenti PPP, client aziendali come AnyConnect, GlobalProtect, FortiClient) e ne cerca i
  PC nella sottorete. I tipi di VPN sono «fornitori» separati nel Core: aggiungerne uno è una riga.
- **Aggiunta senza doppioni**: si spuntano (o si selezionano) più PC e si aggiungono alla cartella scelta,
  creata se serve («PC trovati in rete» di serie). Un PC già nell'elenco (stesso host o IP, stesso nome
  breve o nome MagicDNS, stessa porta) è segnato «già presente» e non viene aggiunto di nuovo. Le nuove
  connessioni non hanno utente né password: si chiedono alla prima connessione o si impostano con *Modifica*.
- **Reti aziendali**: la ricerca è una piccola scansione delle porte; va usata solo su reti proprie o con il
  permesso di chi le gestisce (i sistemi di sicurezza possono segnalarla). La finestra lo ricorda.

**Compatibilità**: nessun cambiamento al formato di `connections.json` (resta la versione 7); i file dalla
1.0.0 alla 1.5.1 si caricano e i PC trovati si aggiungono senza perdere niente.

## 1.5.1

Correzioni segnalate il 23/10 sulla 1.5.0.

**Monitor successivo nella barra a schermo intero**
- Il pulsante per spostare l'app sull'altro monitor è di nuovo nella barra a schermo intero, a sinistra, a
  destra e in basso, nella sezione «Azioni sulla sessione» (la correzione era pronta dopo la 1.5.0 ma non era
  ancora stata rilasciata: vedi sotto).

**Barre ridimensionabili trascinandone il bordo**
- La barra a schermo intero si allarga o si restringe trascinando il bordo verso la sessione (il bordo
  destro della barra sinistra, il sinistro di quella destra, quello in alto della barra in basso, dove
  si cambia l'altezza). La sessione si adatta subito e, con «Adatta alla finestra», anche la risoluzione.
  Limiti: da 120 a 600 pixel e mai oltre metà dello schermo. La misura resta salvata ed è la stessa di
  *Impostazioni → Schermo intero → Larghezza*.
- Anche la barra laterale della finestra si allarga trascinandone il bordo (da 180 a 600 pixel, lasciando
  almeno 300 pixel alle sessioni), sia fissa sia a comparsa, e la larghezza resta salvata. Corretto un
  difetto per cui, all'avvio, il bordo della barra fissa non si poteva trascinare.

**Esportazione e importazione .rdpm con le password**
- Nell'esportazione la scelta proposta è **«Con le password, cifrate»** quando ci sono password salvate
  (delle connessioni o dei profili di credenziali); il dialogo dice quante sono. Scegliendo «Senza
  password» compare un avviso che dice quante password non andranno nel file.
- Le password dei **profili di credenziali condivisi** viaggiano come quelle delle connessioni, e le
  connessioni restano collegate al loro profilo (anche per il gateway).
- Nell'unione una connessione già presente senza password riceve quella del file; se nel file usava un
  profilo e qui non ne ha, viene collegata al profilo importato. Un profilo già presente senza password
  riceve quella del file. Le password già presenti non vengono mai sostituite.
- Dopo l'importazione un **riepilogo** dice quante connessioni sono state aggiunte, quante erano già
  presenti, quante **password** e quanti **profili di credenziali** sono stati importati.

**Compatibilità**: i connections.json dalla 1.0.0 alla 1.5.0 si caricano senza perdite (la barra laterale
ha la larghezza di prima, 280 pixel); il file passa alla versione 7 quando si salva qualcosa.

**Correzioni della barra a schermo intero (dopo la 1.5.0)**
- Pulsanti rapidi: il nome dell'azione non si sovrappone più alla scorciatoia. Se non ci stanno su una
  riga vanno su due (nome sopra, scorciatoia sotto a destra) e un nome troppo lungo si tronca con «…»;
  vale a sinistra, a destra e in basso, anche alla larghezza minima.
- Tornano raggiungibili a schermo intero **Invia Ctrl+Alt+Canc**, **Foto della sessione** e **Monitor
  successivo** (funzioni della 1.1 che stavano nella barra in alto), nella nuova sezione «Azioni sulla
  sessione», mostrata di serie dopo i pulsanti rapidi e attiva sulla sessione visibile. Chi ha già la
  1.5.0 la trova mostrata senza perdere l'ordine e le scelte delle sue sezioni; se la nasconde, resta
  nascosta.

## 1.5.0

**Schermo intero: in alto non c'è più niente**
- Tolta la barra di passaggio che compariva dal bordo superiore, insieme al rilevamento del mouse su quel
  bordo: la parte alta dello schermo resta della sessione remota.
- Le sessioni connesse (con colore, stato e numero di Ctrl+Alt+1…9) stanno ora nella **barra a schermo
  intero**, che sostituisce a schermo intero la barra laterale della finestra.

**Barra a schermo intero personalizzabile** (*File → Impostazioni → Schermo intero*)
- Posizione: a sinistra (predefinita), a destra o in basso; mai in alto (un valore «alto» in un file
  torna a sinistra).
- Modalità: fissa (la sessione si restringe e non viene mai coperta, con la risoluzione che si adatta),
  a comparsa dal bordo del suo lato, con il ritardo scelto, oppure nascosta (si apre con Ctrl+Alt+B).
- Larghezza (o altezza in basso) e ritardo di comparsa.
- Sezioni scelte e ordinate: sessioni connesse (con miniatura o compatte), preferiti, tutte le
  connessioni con ricerca, spazi di lavoro, pulsanti rapidi, testi rapidi.
- I pulsanti rapidi sono le stesse azioni delle scorciatoie (sessione successiva/precedente, schermo
  intero, barra, Panoramica, ricerca rapida, vista affiancata, blocco), con la combinazione accanto.
- Le impostazioni della barra viaggiano nei .rdpm con «Includi le impostazioni».

**Aggiornando dalla 1.1-1.4** la barra si crea dalle impostazioni di prima: a sinistra, fissa o a
comparsa come la barra laterale, con le sessioni connesse (la vecchia barra in alto) in cima. Un
connections.json dalla 1.0.0 alla 1.4.0 si carica senza perdere nulla.

## 1.4.0

**Spazi di lavoro**
- Salvano le sessioni aperte con il loro layout (ordine delle schede, scheda in primo piano, monitor,
  schermo intero, vista affiancata) e le riaprono con un clic dal menu «Spazi di lavoro» o con una
  scorciatoia propria.

**Blocco con PIN**
- PIN di 4-12 cifre salvato solo come impronta PBKDF2 con salt. Blocco con Ctrl+Alt+L, dal menu o dopo
  un tempo di inattività (predefinito 10 minuti); con il PIN impostato l'app parte bloccata.
- Da bloccata: finestre nascoste, password di nuovo cifrate e non lette, nessuna sessione nuova.
- «Ho dimenticato il PIN»: le connessioni restano, le password salvate si cancellano e vanno reinserite.

**Sessioni**
- Profili di qualità per connessione: automatico, rete locale, connessione lenta (colore, sfondo,
  animazioni, temi, compressione), anche nei file .rdp importati ed esportati.
- Sessione tenuta sveglia: segnale periodico contro le disconnessioni per inattività.

**Elenco e importazione**
- Selezione multipla (Ctrl+clic, Maiusc+clic) con azioni di gruppo: connetti, sposta in cartella,
  assegna un profilo di credenziali, elimina con conferma.
- Importazione da CSV con anteprima e associazione delle colonne (separatore ; o ,, virgolette,
  UTF-8 o Excel), righe non valide e doppioni esclusi.
- F1: riepilogo di tutte le scorciatoie.

**Altro**
- Corretto: la Panoramica poteva far comparire un errore se lo schermo non era copiabile (per esempio
  con la sessione di Windows bloccata).
- docs/firma-signpath.md: dati e workflow pronti (disattivato) per chiedere la firma gratuita SignPath.

Un connections.json dalla 1.0.0 alla 1.3.0 si carica senza perdere nulla. Nessun hook di tastiera,
installer a cartella come nella 1.3.

## 1.3.0


**Antivirus (priorità di questa versione)**
- Su diversi PC l'antivirus bloccava l'installer o l'app. Microsoft Defender in locale non trova minacce
  (né nella 1.2.0 né nella 1.3.0): il problema è la reputazione dei file non firmati e l'analisi
  euristica. Per ridurre i segnali sospetti:
  - **tolto l'hook di tastiera** (WH_KEYBOARD_LL): le scorciatoie dentro la sessione funzionano con
    RegisterHotKey, solo mentre RdpManager è in primo piano;
  - l'installer contiene il programma **a cartella**, non più un exe unico compresso (la versione
    portatile resta un exe unico, non compresso);
  - **metadati** completi nell'exe e nell'installer, manifest **asInvoker**, nessun offuscamento.
- Nuovo **docs/falsi-positivi.md**: testo pronto per segnalare il falso positivo a Microsoft e agli
  altri antivirus, e istruzioni per una futura firma del codice (Azure Trusted Signing o SignPath).

**Aggiornamento automatico con conferma**
- All'avvio e ogni 24 ore controlla l'ultima release, scarica l'installer in
  %LOCALAPPDATA%\RdpManager\updates e ne verifica lo SHA256 con SHA256SUMS.txt; i file non validi
  vengono cancellati.
- Solo dopo la verifica compare un avviso con le novità e tre scelte: «Aggiorna ora» (chiude le
  sessioni, installa in silenzio e riapre l'app con le stesse sessioni), «Alla chiusura», «Più tardi».
- Nelle Impostazioni: automatici con conferma (predefinito), solo avviso, spenti. La versione portatile
  apre la pagina della release.

**Migliorie**
- Errori di connessione spiegati: causa probabile e cosa fare (DNS, PC spento, password sbagliata,
  account bloccato, certificato, gateway…).
- Impostazioni in tre schede: Generale, Scorciatoie, Avvio e aggiornamenti.
- Riordino delle connessioni trascinandole (ordine manuale, oppure per nome).
- Esportazione e importazione .rdpm anche delle impostazioni dell'app (a scelta).
- Log a rotazione in %LOCALAPPDATA%\RdpManager\logs, senza password né indirizzi dei PC (questi solo
  con il log dettagliato).

Un connections.json della 1.0.0, 1.1.0 o 1.2.0 si carica senza perdere nulla.

Da provare a mano (vedi «Prova manuale 1.3» nel README): installazione sopra la 1.2.0 sui PC dove
l'antivirus bloccava, aggiornamento automatico verso la versione successiva, messaggi di errore con PC
veri. La prova di aggiornamento silenzioso (verifica/installer.ps1 -Aggiornamento) va lanciata su un PC
pulito.

## 1.2.0


**Trovare e vedere le sessioni**
- Panoramica (Ctrl+Alt+G): griglia di miniature dal vivo delle sessioni connesse, anche a schermo
  intero; clic, Invio o il numero 1-9 per passare alla sessione.
- Ricerca rapida (Ctrl+Alt+Spazio): ricerca approssimata su nome, host ed etichetta (anche con un
  errore di battitura); Invio passa alla sessione aperta o ne apre una nuova.
- Vista affiancata (Ctrl+Alt+S): due sessioni nella stessa finestra con divisione regolabile e
  ricordata, senza riconnettere.

**Credenziali e accesso**
- Profili di credenziali condivisi: utente, dominio e password (cifrata DPAPI) salvati una volta e
  usati da più connessioni, anche per il gateway. Nei file .rdpm seguono le stesse regole delle
  password: esclusi oppure cifrati con la password del file.
- Remote Desktop Gateway per connessione (host del gateway, credenziali uguali o da un profilo),
  anche nei file .rdp importati ed esportati (nuovo: clic destro → Esporta come file .rdp).
- Importazione della cronologia di mstsc (File → Importa dalla cronologia di mstsc): letta dal
  registro HKCU in sola lettura e solo quando lo chiedi.

**Lavorare nelle sessioni**
- Testi rapidi: frammenti salvati che un clic digita nella sessione attiva (menu Sessione, «Invia»,
  «Testi» a schermo intero).
- Cronologia delle connessioni (Ctrl+H): inizio, fine, durata e motivo della disconnessione, con
  filtro per connessione e svuotamento; si può disattivare.

**L'app**
- Icona nell'area di notifica con il menu delle connessioni; volendo, la X lascia l'app lì.
- Scorciatoia globale per richiamare l'app da qualunque programma (predefinita Ctrl+Alt+Maiusc+R,
  RegisterHotKey).
- Tema chiaro, scuro o come Windows.
- Aggiornamento con un clic: scarica l'installer dell'ultima release, ne verifica lo SHA256 con
  SHA256SUMS.txt della release e lo avvia solo dopo la tua conferma; se la verifica fallisce non
  avvia nulla. Da questa versione ogni release contiene SHA256SUMS.txt.
- Impostazioni divise in «Generale» e «Scorciatoie».

Un connections.json della 1.0.0 o della 1.1.0 si carica senza perdere nulla.

Da provare a mano con PC veri (vedi «Prova manuale 1.2» nel README): miniature di sessioni davvero
connesse, un gateway vero, testi rapidi in un PC remoto, aggiornamento con un clic dalla release
successiva.

## 1.1.0

Pensata per chi lavora con più PC remoti insieme.

**Schermo intero dell'app e passaggio rapido fra le sessioni**
- Ctrl+Alt+Invio (o F11): RdpManager diventa una finestra senza bordi sul monitor scelto, con tutte
  le sessioni dentro.
- Barra di passaggio che compare dal bordo in alto: sessioni con colore e stato, clic per passare,
  più Ctrl+Alt+Canc, Foto, Barra laterale, Monitor › ed Esci.
- Scorciatoie che funzionano anche con il fuoco nella sessione remota: Ctrl+Alt+Destra/Sinistra
  (sessione connessa successiva/precedente), Ctrl+Alt+1…9, Ctrl+Alt+Invio, Ctrl+Alt+B. Si cambiano
  in File → Impostazioni. L'hook di tastiera è attivo solo mentre RdpManager è in primo piano.

**Barra laterale**
- Fissa o a comparsa dal bordo sinistro, disponibile anche a schermo intero.
- Preferiti e Recenti in cima, stato di ogni connessione (connessa, in connessione, disconnessa,
  raggiungibile o no sulla porta RDP), colore ed etichetta per connessione.
- Connetti tutta la cartella; Accendi (Wake-on-LAN) con l'indirizzo MAC della connessione.

**Più monitor**
- Scelta del monitor per lo schermo intero (ricordato all'avvio), «Usa tutti i monitor» per
  connessione, adattamento automatico a dimensione e scala (DPI) senza riconnettere, spostamento
  delle finestre staccate da un monitor all'altro.

**Esportazione e importazione (.rdpm)**
- File → Esporta/Importa connessioni: senza password oppure con le password cifrate da una password
  del file (AES-256-GCM, chiave da PBKDF2-SHA256). Nessuna password in chiaro nel file.
- Importazione con «Unisci» (senza doppioni) o «Sostituisci».

**Tra il PC locale e quelli remoti**
- Invia → Incolla appunti come digitazione, Ctrl+Alt+Canc, Foto della sessione (PNG in
  Immagini\RdpManager e negli appunti).
- Opzioni per connessione: audio (qui / sul PC remoto / nessuno), stampanti, microfono.

**Altro**
- Riconnessione automatica con un numero massimo di tentativi.
- Riapertura delle sessioni all'avvio (File → Impostazioni).
- Un `connections.json` della 1.0.0 si carica senza perdite.

Da provare a mano con PC veri (vedi «Prova manuale 1.1» nel README): sessione connessa con
password, DPI con due monitor veri, Ctrl+Alt+Canc, incolla come digitazione, foto,
audio/stampanti/microfono, Wake-on-LAN verso un PC vero.

## 1.0.0

Prima versione: elenco connessioni con cartelle, sessioni in schede con il controllo ActiveX RDP,
Ctrl+Tab, Riconnetti, finestra staccata, «Apri con mstsc», password cifrate con DPAPI, importazione
`.rdp`, ricerca, installer e controllo aggiornamenti.
