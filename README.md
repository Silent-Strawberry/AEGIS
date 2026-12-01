# Bot Mercati

## Che cos'è

Bot Mercati è un bot che lavora 24 ore su 24 su questo PC (NERV).

- **Crypto**: compra e vende in automatico tramite le API dell'exchange. Parte sempre in **SIMULAZIONE**: nessun ordine vero finché non attivi tu la modalità REALE.
- **Azioni**: il bot non tocca il tuo broker. Ti suggerisce gli ordini via Telegram o email; li esegui a mano sul broker e poi confermi con **Eseguito**.
- Simulazioni sullo storico, stime statistiche dei mercati e regole fiscali italiane 2026.
- Il bot non preleva né sposta mai fondi.

## Requisiti

- Windows 10 a 64 bit.
- Git, per scaricare il progetto.
- .NET 8 SDK, solo per costruire il programma (`build.ps1`); per usarlo non serve.
- WebView2 Runtime (di solito è già installato con Edge). Se manca, Bot Mercati si apre nel browser predefinito.

## Installazione

1. In PowerShell vai nella cartella del progetto e costruisci il pacchetto:

   ```powershell
   cd "C:\Users\SHC\Desktop\azioni nerv\BotMercati"
   powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
   ```

2. Apri PowerShell **come amministratore**, con lo stesso utente Windows che userà Bot Mercati, vai nella cartella del progetto e installa:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
   ```

Lo script elenca cosa cambia e procede solo se scrivi `SI`:

1. copia il programma in `app\` dentro la cartella di Bot Mercati (di solito `%LOCALAPPDATA%\BotMercati`, oppure quella scelta con `install.ps1 -Root`) e vi scrive il file `BotMercati.home`, da cui l'app trova i suoi dati. Per metterla altrove, per esempio sul Desktop: `.\install.ps1 -Root "$env:USERPROFILE\Desktop\BotMercati"`; se c'è già un'installazione, sposta anche i dati nella nuova cartella;
2. crea il collegamento "Bot Mercati" sul Desktop e nel menu Start;
3. registra l'attività pianificata "BotMercati Engine": avvia il motore all'accensione del PC, anche senza accesso, con il tuo account Windows;
4. avvia l'app Bot Mercati quando accedi a Windows (valore "BotMercati" nella chiave Run);
5. avvia subito il motore.

Per l'attività pianificata ti chiede una volta la **password di Windows, non il PIN** (con un account Microsoft è la password dell'account Microsoft). Per vedere solo cosa farebbe, senza modificare nulla:

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1 -WhatIf
```

Se cambi la password di Windows, riesegui install.ps1: l'attività pianificata conserva la vecchia password e non riesce più ad avviare il motore. Nel frattempo l'app avvia il motore da sola e lo segnala; Impostazioni → Avvio automatico mostra l'ultimo avvio non riuscito.

## Primo avvio

- Apri Bot Mercati dal collegamento "Bot Mercati" sul Desktop o nel menu Start.
- Nella barra delle notifiche (vicino all'orologio) c'è l'icona di Bot Mercati, con il menu **Apri Bot Mercati**, **Avvia bot**, **Ferma bot**, **Esci**. Se non la vedi, è tra le icone nascoste: clic sulla freccia `^` accanto all'orologio.
- Chiudere la finestra non ferma nulla: il motore continua a lavorare in background.
- L'interfaccia è su `http://127.0.0.1:8790`, raggiungibile solo da questo PC.

## Password dell'app

- Si imposta in **Impostazioni → Sicurezza** (almeno 8 caratteri).
- Serve per salvare le chiavi dell'exchange, cambiare i limiti di rischio, attivare la modalità REALE e sbloccare il bot dopo un blocco di rischio.
- Non è la password di Windows.
- Se la dimentichi:
  1. chiudi l'app: icona di Bot Mercati → **Esci** (se chiede se fermare anche il motore, rispondi **Sì**);
  2. in PowerShell amministratore ferma il motore:
     `Disable-ScheduledTask -TaskName 'BotMercati Engine'; Stop-ScheduledTask -TaskName 'BotMercati Engine'`
  3. apri `data\config.json` nella cartella di Bot Mercati (di solito `%LOCALAPPDATA%\BotMercati`, oppure quella scelta con `install.ps1 -Root`) con il Blocco note e, nella sezione `security`, scrivi `"passwordHash": null`; salva;
  4. riavvia il motore: `Enable-ScheduledTask -TaskName 'BotMercati Engine'; Start-ScheduledTask -TaskName 'BotMercati Engine'`
  5. riapri Bot Mercati e imposta una nuova password in **Impostazioni → Sicurezza**.

  Le chiavi e i dati restano. L'accesso da rete resta spento finché non imposti di nuovo una password.

## Collegare l'exchange

- Exchange di riferimento: **Bitvavo**. Seconda scelta: OKX UE. Kraken e Coinbase sono selezionabili.
- Prima di aprire un conto, verifica la licenza MiCA dell'exchange nel **registro ESMA** (in Italia operano solo i CASP autorizzati; Binance non è autorizzata in Italia).
- Sul sito dell'exchange crea una chiave API con permessi **solo lettura e trading**, **senza permesso di prelievo**, e con la whitelist IP se l'exchange la offre.
- In Bot Mercati, **Crypto → Connessione**: scegli l'exchange, incolla le chiavi, spunta "La chiave NON ha il permesso di prelievo", premi **Salva chiavi** e poi **Test**.
- La SIMULAZIONE usa solo dati pubblici e non richiede chiavi.

## Telegram

1. In Telegram apri @BotFather, invia `/newbot` e segui le istruzioni: alla fine ricevi il **token** del bot.
2. Apri la chat con il tuo nuovo bot e scrivi `/start`.
3. Il chat id di una chat privata è il tuo Id utente: te lo dice @userinfobot.
4. In Bot Mercati, **Azioni → Notifiche**: inserisci token e chat id, salva e premi **Invia prova**. Deve arrivare `Test Bot Mercati: notifiche Telegram attive.`

Comandi: `/stato` (situazione del bot) e `/stop` (lo stesso STOP del pulsante rosso); sugli ordini suggeriti trovi i pulsanti **Eseguito** e **Ignora**. Da Telegram non si attiva la modalità REALE, non si sblocca un blocco di rischio e non si cambiano i limiti.

## Simulazione e modalità REALE

- **SIMULAZIONE** (ambra): portafoglio finto con prezzi veri. È la modalità predefinita.
- **REALE** (rosso): solo per le crypto, con ordini veri sull'exchange. Si attiva solo quando:
  - il test delle chiavi è riuscito;
  - hai spuntato "La chiave NON ha il permesso di prelievo";
  - hai fatto almeno un backtest della strategia (Simulazioni);
  - il bot ha lavorato almeno **7 giorni** in SIMULAZIONE con la stessa strategia e gli stessi limiti di rischio (cambiarli fa ripartire il conteggio).
- Poi in **Crypto → Modalità** scrivi `ATTIVA` e la password dell'app. Dopo l'attivazione il bot resta fermo finché non premi **Avvia bot**.
- Torni in SIMULAZIONE con un clic (**Torna alla SIMULAZIONE**).

### Prima volta in REALE

- Gli ordini veri (acquisto, vendita, stop di emergenza) **non sono stati provati contro l'exchange durante lo sviluppo**: solo con un exchange simulato.
- Per i primi giorni tieni un budget piccolo e un **Importo massimo per ordine** basso (per esempio 50 €).
- Dopo il primo ordine e il primo stop di emergenza, controlla sul sito dell'exchange che esistano entrambi, con la quantità e il prezzo attesi.
- Su OKX, controlla che l'esecuzione di uno stop di emergenza compaia nel Diario come "Eseguito".

## Pulsante STOP

- È rosso e sempre visibile, in basso nella barra a sinistra.
- Annulla gli ordini di ingresso e di presa di profitto ancora aperti, lascia sull'exchange gli stop di emergenza e **non vende** le posizioni.
- Per ripartire premi **Avvia bot**.
- **Rimuovi stop di emergenza** (Crypto → Posizioni) è un comando separato, con conferma e password dell'app.
- `/stop` su Telegram fa lo stesso STOP.

## Dove sono i dati

Tutto in `data\` dentro la cartella di Bot Mercati (di solito `%LOCALAPPDATA%\BotMercati`, oppure quella scelta con `install.ps1 -Root`):

- `config.json`: impostazioni (senza chiavi);
- `secrets.bin`: chiavi dell'exchange, token Telegram e password email, cifrati con DPAPI per il tuo utente Windows. Su un altro PC o con un altro utente le chiavi vanno reinserite;
- `botmercati.db`: database di ordini, posizioni, diario e simulazioni;
- `backups\`: copie del database;
- `logs\`: log del motore e dell'app.

Il programma è in `app\`, nella stessa cartella.

## Backup

- Automatico ogni notte dopo le 03:30; restano gli ultimi 14 in `backups\`.
- Backup a mano: **Impostazioni → Backup → Crea backup ora**.
- Ogni tanto copia l'intera cartella `data` su un disco esterno.

## Aggiornamento

Rifai `build.ps1` e poi `install.ps1` come nell'installazione: lo script chiude l'app, ferma il motore, sostituisce il programma e riavvia il motore. Gli stop di emergenza già piazzati restano sull'exchange. I dati restano.

- Lo script chiede di nuovo la password di Windows (per registrare l'attività pianificata).
- Alla fine riapri Bot Mercati dal collegamento: lo script chiude l'app e non la riapre.

## Disinstallazione

**Se hai usato la modalità REALE**: dopo la disinstallazione le posizioni aperte e gli stop di emergenza restano sull'exchange e nessuno li gestisce più. Prima di disinstallare: premi STOP, togli gli stop di emergenza con **Crypto → Posizioni → Rimuovi stop di emergenza** (finché ci sono, le monete restano impegnate), chiudi le posizioni sul sito dell'exchange (oppure tienile sapendo che nessuno le sorveglia) e torna in SIMULAZIONE.

In PowerShell **come amministratore**:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "<cartella di Bot Mercati>\app\uninstall.ps1"
```

(`<cartella di Bot Mercati>` è di solito `%LOCALAPPDATA%\BotMercati`, oppure quella scelta con `install.ps1 -Root`.) Rimuove attività pianificata, avvio all'accesso, collegamenti, programma e file `BotMercati.home`, dopo che hai scritto `SI`. I dati restano in `data\` nella cartella di Bot Mercati. Per cancellare anche i dati aggiungi `-RemoveData`: lo script chiede di scrivere `CANCELLA`.

Se avevi creato la regola del firewall per l'accesso da rete, toglila nella stessa PowerShell amministratore:

```powershell
Remove-NetFirewallRule -DisplayName "Bot Mercati LAN"
```

## Antivirus ESET

Gli exe di Bot Mercati non sono firmati digitalmente. Solo se ESET li segnala, aggiungi un'esclusione per la sola cartella `app\` dentro la cartella di Bot Mercati (di solito `%LOCALAPPDATA%\BotMercati`, oppure quella scelta con `install.ps1 -Root`) e segnala il falso positivo a ESET. Non disattivare l'antivirus.

## Windows Update

- Imposta l'orario di attività sulle ore in cui il bot lavora: **Impostazioni → Aggiornamento e sicurezza → Windows Update → Modifica orario di attività**.
- Dopo un riavvio il motore riparte da solo, anche prima dell'accesso, riconcilia ordini e saldi con l'exchange e invia "Bot riavviato alle HH:MM".

## Accesso da rete (facoltativo)

- Si attiva in **Impostazioni → Sicurezza** (porta 8791). Serve la password dell'app.
- Non c'è HTTPS: la password viaggia in chiaro, quindi da fuori casa collegati tramite VPN.
- Regola del firewall, da PowerShell amministratore:

  ```powershell
  New-NetFirewallRule -DisplayName "Bot Mercati LAN" -Direction Inbound -Protocol TCP -LocalPort 8791 -Profile Private -Action Allow
  ```

- Vale dal riavvio successivo del motore. Il motore è dell'attività pianificata: riavvia il PC, oppure in una PowerShell amministratore:

  ```powershell
  Stop-ScheduledTask -TaskName "BotMercati Engine" -TaskPath '\'
  Start-ScheduledTask -TaskName "BotMercati Engine" -TaskPath '\'
  ```

## Avvertenze

- Bot Mercati **non è consulenza** finanziaria né fiscale.
- Le stime di mercato sono `Stime statistiche basate sul passato, non previsioni.`
- Ogni importo fiscale è una `Stima, da verificare con un commercialista.`
- Con il trading si può perdere denaro: usa solo soldi che puoi permetterti di perdere.
