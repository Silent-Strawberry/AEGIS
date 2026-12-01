# End-to-end verification on NERV (Task 29)

This file records **Phase 1 only**. Phase 1 uses a throw-away data folder, `BOTMERCATI_HOME = %TEMP%\bm-e2e`, and SIMULAZIONE with public market data and no exchange keys.

- Date: 01/12/2026. Times are Rome local time (CET, UTC+1) unless marked Z (UTC).
- The real `%LOCALAPPDATA%\BotMercati` was never created.
- Nothing was installed: no scheduled task, no Run key, no shortcuts, no elevation, no `w32tm`.

Status words:
- **OK**: the step met its Expected text.
- **KO**: it did not; the detail and the fix follow.
- **IN ATTESA (serve l'utente)**: the step needs the user (Telegram token, a phone, a screen capture).
- **IN ATTESA (consenso dell'utente)**: an [ASK USER FIRST] step that the controller runs later with the user.

**equivalente API** marks a step where a click in the window or the tray was replaced by its documented API call; nobody was at the screen. Every call took the token from the `bm-token` meta of `GET /`. Mutating calls sent `Origin: http://127.0.0.1:8790`.

## Environment

| Item | Value |
|---|---|
| OS (`[Environment]::OSVersion`) | Microsoft Windows NT 10.0.19045.0 (Windows 10 Pro) |
| `dotnet --version` | 8.0.428 |
| Package, run 1 (`dist\BotMercati\version.txt`) | `b0b371b 2026-12-01 09:56` |
| Package, run 2 (after the Step 6 fix) | `ec34078 2026-12-01 10:04` |
| Engine version (`/api/health`) | 0.1.0 |
| WebView2 runtime (desktop log) | 158.0.4370.45 |
| Brave (screenshots) | 158.1.100.59 |

## Runs

**Run 1** (09:55–10:03): Steps 1–6 on package `b0b371b`. Step 6 was KO: the backtest history had a 3-year hole.

The fix is commit `ec34078` (`fix(exchange): keep paging daily candles past a short window`), with a regression test.

Run 1 was then closed:
- the desktop was ended, then `POST /api/engine/shutdown` → 202, and the engine exited with code 0 in 0,2 s;
- `bm-e2e` was deleted.

**Run 2** (10:03–10:16): the package was rebuilt, and Steps 1–7, 10 and 11 ran again in a fresh `bm-e2e`, in the brief's order. As in run 1, the bot cached its last 400 days before the backtest, which is the case that exposed the bug.

The step log below is run 2. The run 1 values are noted where they matter.

## Step log

### Step 1: tests and package. OK

**Run 1, 09:55:**
- `git status --short`: clean.
- `dotnet test`: **489 total, 488 passed, 0 failed, 1 skipped**. The skipped test is `BitvavoPublicSmokeTests.BitvavoPublic_BtcEur`, a network smoke test skipped by design.
- `build.ps1` (09:55:49–09:56:18):
  - Release tests passed;
  - UI checks 44/44 (`Controlli UI superati.`);
  - `Pacchetto pronto: …\dist\BotMercati (b0b371b 2026-12-01 09:56)`.

**Run 2, 10:03:**
- After the fix: `dotnet test` gave **490 total, 489 passed, 0 failed, 1 skipped** (the same smoke test), and `dotnet build BotMercati.sln --no-incremental` gave `Avvisi: 0`, `Errori: 0`.
- `git status --short`: clean (fix committed).
- `build.ps1` (10:03:38–10:04:09):
  - Release tests 490 total, 489 passed, 1 skipped;
  - UI checks 44/44;
  - `Pacchetto pronto: …\dist\BotMercati (ec34078 2026-12-01 10:04)`.

### Step 2: selftest (Phase 1 data folder). OK

10:04:13 (run 1 at 09:56:30, same lines, skew −128 ms). Command: `$env:BOTMERCATI_HOME = "$env:TEMP\bm-e2e"; & .\dist\BotMercati\BotMercati.Engine.exe --selftest`

```
Autotest di Bot Mercati 0.1.0 (cartella dati: C:\Users\SHC\AppData\Local\Temp\bm-e2e\data)
[OK] Configurazione predefinita (config.json non ancora creato)
[OK] Cifratura DPAPI funzionante
[OK] Database pronto (schema 1)
[OK] Porta 8790 libera
[OK] api.bitvavo.com raggiungibile
[OK] query1.finance.yahoo.com raggiungibile
[OK] api.alternative.me raggiungibile
[OK] Ora dell'exchange: scarto -133 ms
Autotest superato.
exit 0
```

|−133| ms < 5000 ms, so there is no clock skew and no `w32tm`.

### Step 3: packaged desktop and UI. OK (the password via equivalente API)

10:04:25. Command: `Start-Process .\dist\BotMercati\BotMercati.Desktop.exe`, from the PowerShell that holds `BOTMERCATI_HOME`.

- `/api/health` answered `{"ok":true,"version":"0.1.0"}` after **5,9 s** (run 1: 5,8 s).
- `BotMercati.Engine.exe --headless` (pid 9532) is a child of the desktop (pid 22196), started by the watchdog. Desktop log:
  `Motore non raggiungibile` → `Motore avviato dall'app (pid 9532)` → `Motore raggiungibile`.
- The window opened:
  - desktop log `Finestra aperta (WebView2 158.0.4370.45)`;
  - main window title `Bot Mercati`;
  - a WebView2 child process whose user data is in `bm-e2e\webview2`.
- It shows Pannello with the amber `SIMULAZIONE` pill and the watermark (`01-pannello.png`, same page in headless Brave).
- **Tooltip** (derived from `/api/status` through `TrayText.Tooltip`, so equivalente API): `mode=paper`, `running=false`, `halted=false` → `Bot Mercati — SIMULAZIONE — fermo`. The tray itself still needs the user's look (`08-tray.png`).
- Listeners of all BotMercati processes: only **`127.0.0.1:8790`** (engine pid 9532). There is no `0.0.0.0` or `::` listener.
- **Password (equivalente API):** at 10:04:32, `PUT /api/settings/security {"newPassword":"e2e-Prova-2026","lanEnabled":false}` → `{"passwordSet":true,"lanEnabled":false,"lanPort":8791}`. Diario: `Password dell'app impostata`. The password exists only in this deleted temp folder.

### Step 4: crypto paper on Bitvavo with public data. OK (save and start via equivalente API)

**Settings** (10:04:38):
- `GET /api/crypto/connection`: `exchangeId=bitvavo`, no key (`apiKeyLast4` null, `secretSet` false), mode `paper`.
- `PUT /api/crypto/settings` with the password:
  - `budgetEur 1000`;
  - `watchlist ["BTC/EUR","ETH/EUR"]`;
  - `strategy {kind:"trend", trend:null}`, which is the preset, as the UI sends it when untouched;
  - `assignedHoldings []`.
  - Answer: budget 1000, both symbols, kind `trend`, no warnings.

**Start** (10:04:39): `POST /api/bot/start` → `running=true`. Diario: `Bot avviato da ui`. Tooltip (derived): `Bot Mercati — SIMULAZIONE — attivo`.

**HUD** (`/api/hud`, sampled every 10 s, 10:04:42–10:05:42):

| Time | BTC/EUR last | BTC/EUR asOf (Z) | ETH/EUR last | ETH/EUR asOf (Z) | stale | spark |
|---|---|---|---|---|---|---|
| 10:04:42 | 55 853 | 09:04:30.914 | 1 562,91 | 09:04:32.213 | false | 30 / 30 |
| 10:05:02 | 55 859 | 09:04:50.920 | 1 563,18 | 09:04:52.225 | false | 30 / 30 |
| 10:05:22 | 55 842 | 09:05:10.977 | 1 563,84 | 09:05:12.269 | false | 30 / 30 |
| 10:05:42 | 55 866 | 09:05:30.943 | 1 564,61 | 09:05:32.247 | false | 30 / 30 |

- `asOf` advances every **~20 s**. The quotes are never stale, so not dimmed (`01-pannello.png` shows them full colour with a sparkline).
- BTC/EUR against `https://api.bitvavo.com/v2/ticker/price?market=BTC-EUR` at 10:05:42: hub 55 866, Bitvavo 55 869, so **−0,005 %**, within 0,5 % (run 1: +0,002 %).
- **Fear & Greed:** value 12, `Paura estrema`, not stale.
- **Stime** (`/api/estimates?symbols=BTC/EUR,ETH/EUR` and `05-stime.png`):

  | Symbol | Light | 1 week, 68 % | 1 month, 68 % | Explanations |
  |---|---|---|---|---|
  | BTC/EUR | red | 51 532–58 065 € | 48 343–61 896 € | 4 |
  | ETH/EUR | red | 1 409–1 658 € | 1 291–1 810 € | 4 |

  - The banner reads exactly `Stime statistiche basate sul passato, non previsioni.`
  - Halving: 31 months since the last, about 16 to the next.
- **Diario:** `decision` entries `Decisione giornaliera su BTC/EUR: prezzo sotto SMA200` and `… ETH/EUR …` at 10:05:33, **55 s** after the start (run 1: 39 s).
  - `/api/crypto/orders?state=open` and `?state=closed` are both `[]`, so there is no `order` with `isPaper` false.
  - There is no order of any kind: both symbols are below SMA200, so no entry.

### Step 5: stocks with delayed data and calendar. OK (case: during the Milan session)

10:06:02, Borsa Italiana in `continuous`. This step was judged against the P59/P64 Expected text.

**Watchlist** (`/api/stocks/settings`): `ENI.MI, ISP.MI` (default; nothing to add).

**Quotes at 10:06:02** (`/api/hud`):

| Symbol | last | asOf (Z) | Behind the clock | stale |
|---|---|---|---|---|
| ENI.MI | 24,75 | 08:50:30 | 15,5 min | false |
| ISP.MI | 5,766 | 08:50:20 | 15,7 min | false |

Pannello and Mercato live show `agg. HH:MM · ritardo ~15 min` (`01-pannello.png`), and the Azioni calendar card says `Milano: dati in ritardo di ~15 min.` (`03-azioni.png`).

**Calendar** (`/api/stocks/calendar` and the `03-azioni.png` card):
- Borsa Italiana: phase `continuous` (`APERTA`), consistent with 10:06. Next open `2026-12-02T08:00Z` (02/12/2026 09:00).
- Holidays include 24/12/2026, 25/12/2026 and 31/12/2026.
- NYSE: `preMarket` (`PRE-APERTURA`), next open 01/12/2026 15:30.
- Last useful trade dates: **29/12/2026 (Milano)** and **30/12/2026 (NYSE)**. Pannello also shows the year-end alert.

### Step 6: backtest BTC/EUR 01/01/2019 → 30/11/2026. KO in run 1, fixed, OK in run 2

**Request (equivalente API of the Simulazioni form):** `POST /api/sim/backtest` with:
- `symbols ["BTC/EUR"]`, `from 2019-01-01`, `to 2026-11-30`;
- `strategy {kind:"trend", trend:null}` (Trend + ATR preset);
- `initialCapitalEur 10000`, `feeRate 0.0025`, `slippageRate 0.001`;
- `applyTaxes true`, `regime dichiarativo`, `inSampleFraction 0.7`.

The form sends exactly this body; its defaults are already 10.000 / 0,25 / 0,1 with taxes on and the 70 % split.

**Run 1, 09:58:55. KO.**
- The answer came in 4,8 s, but the equity series had **1839 points for 2890 days**.
- There was one hole: **2022-12-10 → 2025-10-28 (1053 days without candles)**. The CAGR and drawdown of run 1 were therefore wrong (in-sample CAGR −0,21 %, max drawdown −4,47 %).
- Cause: ccxt asks Bitvavo for the window `[since, since + 1440 days)`. A public call with `start` 2019-01-01 returns 1374 rows, from 08/03/2019 to 10/12/2022, because Bitvavo's history starts on 08/03/2019.
  - `CcxtExchangeAdapter.GetDailyCandlesAsync` (Task 16) stopped on that short page.
  - The candle cache already held the bot's last 400 days (from 28/10/2025), written by Step 4. The loader saw a cache that reached today and never noticed the hole.
- Fix (`ec34078`): a short page no longer ends the paging, which goes on from the last candle until today. An empty window before any candle moves on one window. The bot's daily fetch stays a single request.
- Regression test `CcxtExchangeAdapterTests.DailyCandles_WindowStartingBeforeListing_PagesOnToToday`:
  - RED before the fix: `Expected (2019-03-08, 2026-12-01)`, `Actual (2019-03-08, 2022-12-10)`;
  - GREEN after the fix (8/8 in the class);
  - full suite 489 passed, 1 skipped.

**Run 2, 10:06:12. OK.** The answer came in 5,4 s.
- **2891 equity points, one per day, 0 gaps**, from 01/01/2019 to 30/11/2026.
- 159 trades in the list.
- Taxes paid: 335,79 €.

| Period | CAGR (rendimento annuo composto) | Max drawdown | Sharpe | % vincenti | Esposizione | Trades | Capitale finale |
|---|---|---|---|---|---|---|---|
| Strategy, in-sample (70 %, to 15/07/2024) | **+0,35 %** | **−5,42 %** | 0,19 | 45,5 % | 2,3 % | 105 | 10 197,39 € |
| Compra e tieni, in-sample | **+68,12 %** | **−73,60 %** | 1,13 | — | 100 % | 1 | 182 449,97 € |
| Out-of-sample (30 %, Periodo di verifica, from 15/07/2024) | **−1,32 %** | **−4,43 %** | −0,86 | 30,3 % | 2,2 % | 54 | 9 880,73 € |

- Warnings, in Italian:
  - `Ottimizzare sul passato non garantisce risultati futuri.`
  - `Storico prima del 08/03/2019 preso dalle candele pubbliche di Coinbase.`
- The run is in the history: `GET /api/sim/backtests` → id 1, `BTC/EUR`, `trend`, CAGR 0,35 %, max DD −5,42 %. The UI Storico row reads `01/12/2026 10:06 BTC/EUR Trend + ATR 0,4% -5,4%`.
- `04-simulazioni.png`, opened from Storico, shows:
  - the equity curve against compra-e-tieni on the canvas, with the `Verifica` marker;
  - the stats table for Strategia / Compra e tieni / Periodo di verifica;
  - both warnings, the taxes line and the trade list.

**Recorded values:** CAGR **+0,35 %** and max drawdown **−5,42 %**. These are the brief's figures, which the UI and the history list show; they are in-sample. Buy and hold: CAGR +68,12 %, max drawdown −73,60 %.

### Step 7: screenshots of every view. OK (method changed, see DEVIATIONS); `08-tray.png` IN ATTESA (serve l'utente)

10:11:50–10:13:02. Headless Brave 158 with the throw-away profile `%TEMP%\bm-shots`. Telegram was not configured, so no chat id is visible.

The brief's `--screenshot` command never wrote a PNG for the app pages and did not exit (`--timeout=12000` included); the same command on `/api/health` worked in 0,6 s. So the same headless Brave was driven through the DevTools protocol on `127.0.0.1:9333`:
- each view loaded fresh at 1440×900 with 9 s for its data;
- the viewport then grew to the full height of the view;
- for Simulazioni, the Storico row of the Step 6 run was opened first.

Each PNG was opened and checked:

| File | Size | Content checked |
|---|---|---|
| `01-pannello.png` | 1440×900 | SIMULAZIONE pill and watermark; portfolio 1.000,00 €; tiles BTC/ETH/ENI/ISP with sparklines; ENI/ISP `ritardo ~15 min`; year-end alert; Diario lines; Mercato live with Fear & Greed 12 |
| `02-crypto.png` | 1440×2158 | REALE checklist (connection and keys missing, 0,0 days of 7); Bitvavo, no keys; budget 1.000; watchlist BTC/EUR, ETH/EUR; Trend + ATR preset fields; paper balance; no positions or orders |
| `03-azioni.png` | 1440×2564 | no pending suggestions; empty portfolio; rules (watchlist ENI.MI, ISP.MI); empty Notifiche; calendar card (APERTA, next open, holidays, 29/12 and 30/12, delay note) |
| `04-simulazioni.png` | 1440×4000 (capped) | Step 6 result opened from Storico: equity against compra e tieni, stats for the three periods, warnings, taxes, trades. The Storico card itself is below the 4000 px cap. |
| `05-stime.png` | 1440×1484 | exact banner; crypto context (Fear & Greed 12, halving); cards BTC/EUR, ETH/EUR (red), ENI.MI (green), ISP.MI (yellow) with 1-week and 1-month ranges and explanations |
| `06-diario.png` | 1440×900 | filters, CSV export, the 7 entries of the run (restart, config, manual, 2 decisions) |
| `07-impostazioni.png` | 1440×2096 | default risk limits **10 %, 20 %, 500 €, 10/giorno, 3 %, 15 %**; fisco; Sicurezza; Avvio automatico `non registrata`; backup folder in `bm-e2e`; data folder in `bm-e2e` |
| `08-tray.png` | — | **IN ATTESA (serve l'utente)**: tray tooltip and open menu, captured by the user |

The headless instance was stopped through its own process tree; the user's Brave was not touched.

### Step 8: Telegram test. N/A (Telegram not configured, by the user's decision; see Phase 2)

Needs the user's bot token and chat id, typed by the user into Azioni → Notifiche, and a phone. Not run in Phase 1.

### Step 9: suggestion and Eseguito from Telegram. N/A for Telegram (user decision); Eseguito/Ignora stay in the web UI, still to be seen during a Borsa session

Needs Step 8, and the user pressing Eseguito/Ignora and `/stop` in Telegram during a Borsa session. Rulings P76 (start the bot before saving the PAC rules) and P59/P64 apply when it runs.

### Step 10: kill test with the desktop watchdog. OK (Telegram part IN ATTESA)

- Bot already running from Step 4 (`running=true`, engine pid 9532, child of desktop 22196).
- **Kill at 10:13:46.180** (`09:13:46.180Z`): `Stop-Process -Name BotMercati.Engine -Force`.
- `/api/health` answered again after **8,5 s**. The new engine is **pid 22080**, started at 10:13:54.010 and a child of the desktop (22196). It came back with `running=true`, `halted=false`.
- `desktop-20261201.log`:
  ```
  2026-12-01T09:13:50Z Motore non raggiungibile
  2026-12-01T09:13:54Z Motore avviato dall'app (pid 22080)
  2026-12-01T09:13:56Z Motore raggiungibile
  ```
- Diario: one new `restart` entry, id 8, at 09:13:54.339Z: **`Motore avviato dopo un arresto imprevisto`**, data `{"previousClean":false}`.
- Reconciliation: `engine-20261201.log` at 09:13:56.027Z has `Riconciliazione all'avvio: 0 esecuzioni applicate, 0 ordini chiusi, 0 aggiornati, 0 sconosciuti`. That is after the restart entry and before any loop.
  - The reconciliation writes a Diario row only on a failure or a change.
  - Until 10:15:38 (after one more crypto cycle) the Diario has no new `order`, `fill` or `mode` entry, and the orders lists are `[]`.
- Telegram `Bot riavviato alle 10:13, causa: arresto imprevisto (crash, blackout o riavvio forzato)`: **IN ATTESA (serve l'utente)**, since Telegram is not configured in Phase 1. The text comes from `NotificationHub.RestartText`; the notification is queued at every start.

### Step 11: graceful exit and Phase 1 cleanup. OK (Esci → Sì via equivalente API)

**Esci → Sì** (10:15:51):
- The desktop (pid 22196) was ended with `Stop-Process`. Then `POST /api/engine/shutdown` → **202 `{"ok":true}`**.
- The engine (pid 22080) exited after 0,2 s with **exit code 0**; nothing BotMercati or WebView2 was left.
- Diario:
  - `manual` `Arresto del motore richiesto dall'app desktop` at 09:15:51.020Z;
  - `restart` `Motore arrestato regolarmente` at 09:15:51.231Z, data `{"clean":true}`.

**Reopen** (10:16:00): `Start-Process .\dist\BotMercati\BotMercati.Desktop.exe` from the same PowerShell, with the variable inherited.
- Health came back after 6,3 s; engine pid 9044 is a child of desktop 21612.
- Diario id 11 at 09:16:06.105Z: **`Motore avviato (arresto precedente regolare)`**, data `{"previousClean":true}`.

**Esci → Sì again** (10:16:14): desktop ended, `POST /api/engine/shutdown` → 202, engine exited after 0,2 s with code 0.

**Cleanup** (10:16):
- `Remove-Item "$env:TEMP\bm-e2e" -Recurse -Force` → folder gone.
- `Remove-Item Env:BOTMERCATI_HOME` → the variable is not set in the process, User or Machine scope.
- No BotMercati process left; no listener on 8790.
- `%LOCALAPPDATA%\BotMercati` does not exist; scheduled task `BotMercati Engine` not registered; no `BotMercati` Run value.
- `%TEMP%\bm-shots` (screenshot profile): see Punti aperti.

### Step 12: install on NERV. OK (see Phase 2)

[ASK USER FIRST]. The controller runs it later with the user; ruling P71 applies.

### Step 13: real configuration. OK (password, Bitvavo key, budget; no Telegram; see Phase 2)

The user sets their own password and the Telegram token after Step 12.

### Step 14: kill test on the installed engine. OK (see Phase 2)

[ASK USER FIRST].

### Step 15: reboot NERV. OK (shutdown and power-on; see Phase 2)

[ASK USER FIRST].

## Goals G1–G8 (as far as Phase 1 allows)

| Goal | Evidence | Phase 1 |
|---|---|---|
| G1 Pannello/HUD | Steps 3–5; `01-pannello.png`; `05-stime.png` (Fear & Greed 12 `Paura estrema`, halving 31/16 months) | OK |
| G2 Crypto | Step 4 (paper on Bitvavo public data, decisions in Diario, no orders); `02-crypto.png`; tests `CryptoBotTests`, `LiveGateTests`, `ExchangeLayerTests`, `CcxtMappingTests`, `PaperExchangeAdapterTests`, `CcxtExchangeAdapterTests` (new regression test) | OK |
| G3 Azioni | Step 5 (delayed quotes, calendar); `03-azioni.png`; `StockAdvisorTests`, `CsvImportTests`. Step 9 (suggestion, Eseguito/Ignora from Telegram) still to do | partial: Step 9 IN ATTESA |
| G4 Simulazioni | Step 6 (backtest, compra e tieni, out-of-sample; KO fixed in `ec34078`); Step 4 (paper trading running); `04-simulazioni.png`; `BacktesterTests` | OK |
| G5 Stime | Step 4; `05-stime.png` with the exact banner; `MarketEstimatorTests` | OK |
| G6 Regole | `07-impostazioni.png` with default limits (10 %, 20 %, 500 €, 10/giorno, 3 %, 15 %); `RiskManagerTests`, `TaxLedgerTests`, `MarketCalendarTests`, `ExitRulesTests`, `TrendAtrStrategyTests`. STOP via Telegram (Step 9) still to do | partial: Step 9 IN ATTESA |
| G7 Desktop | Step 10 (watchdog restart in 8,5 s, `restart` entry, reconciliation), Step 11 (graceful stop, exit code 0, `arresto precedente regolare`). Still to do: `08-tray.png`, Telegram "Bot riavviato", Steps 12, 14, 15 (task restart, start before login) | partial: IN ATTESA |
| G8 Sicurezza | Step 2 DPAPI OK; Step 3 loopback-only listener `127.0.0.1:8790`; `SecretStoreTests`, `SecurityMiddlewareTests`, `ScrubbingLoggerTests`. Step 8 (token absent from logs and config) still to do | partial: Step 8 IN ATTESA |

The test classes above all exist and pass in the 489-test suite.

## Anti-goal checks (Phase 1)

- **No live mode or live order.**
  - Diario has no `mode` entry, and no `order` or `fill` entry, in either run.
  - `/api/crypto/orders?state=open|closed` was `[]` in every check (10:05:50, 10:15:38).
  - `/api/status` was `mode: paper` throughout, and the crypto connection has no keys.
- **KAIRA untouched.** At 10:15, with the engine running, `Get-NetTCPConnection -State Listen -LocalPort 8765,8766,8769,8770,8779,47420` returned **no listener at all**. BotMercati listened only on `127.0.0.1:8790`. No KAIRA folder was opened.
- **One message per outage.** Step 10's single kill produced exactly **one** Diario `restart` entry (`arresto imprevisto`). The Telegram count is IN ATTESA (Telegram not configured). Steps 14 and 15 are IN ATTESA.
- **No system change.**
  - Scheduled task `BotMercati Engine` not registered; no Run value `BotMercati`.
  - `%LOCALAPPDATA%\BotMercati` absent; `BOTMERCATI_HOME` not set at User or Machine level.
  - Nothing elevated; `install.ps1` and `uninstall.ps1` not run.

## Punti aperti

1. **Step 6, KO in run 1, fixed.** Commit `ec34078`, test `CcxtExchangeAdapterTests.DailyCandles_WindowStartingBeforeListing_PagesOnToToday`; run 2 is OK.
   - A data folder that already holds such a hole keeps it until a backtest asks for an earlier start, or the next UTC day: the loader's once-per-day download memo (R13) and its check of the cache ends only.
   - Correction (final review F24): the line above was wrong. The loader checked only the ends of the cache, so such a hole would have stayed for good, also on later days. Since F24 the loader also requires no gap of more than 2 days (crypto) or 7 calendar days (stocks) between cached candles, downloads again on a hole (at most once per UTC day), and the backtest warns `Mancano candele di {symbol} dal … al …: risultati non affidabili` for every hole that remains; a history cut by the adapter's page cap is warned too.
   - No real data folder exists yet, so nothing to repair.
2. **Step 7 `08-tray.png`.** IN ATTESA (serve l'utente): tray tooltip and open menu.
3. **Step 7 method.** The brief's `brave --screenshot` command hangs on the app pages (Brave 158, SSE stream). The screenshots were taken through the DevTools protocol instead (DEVIATIONS `Task 29 — screenshots through the DevTools protocol`). Retake Step 7 the same way if needed.
4. **Step 8 Telegram test.** IN ATTESA (serve l'utente).
5. **Step 9 suggestion / Eseguito / Ignora / `/stop` from Telegram.** IN ATTESA (serve l'utente); needs Step 8 and a Borsa session, with P76.
6. **Step 10 Telegram `Bot riavviato … arresto imprevisto …`.** IN ATTESA (serve l'utente); needs Step 8.
7. **Steps 12, 14, 15 (install, kill of the installed engine, reboot).** IN ATTESA (consenso dell'utente).
8. **Step 13 (real password and Telegram after install).** IN ATTESA (serve l'utente).
9. **GUI clicks.** Steps 3, 4 and 11 used the API equivalents (DEVIATIONS `Task 29 — GUI steps through the API`). The Esci dialog text and the tray menu are still to be seen by the user, with `08-tray.png`.
10. **Leftover `%TEMP%\bm-shots\Default`.** The screenshot profile could not be deleted: 234 files answer "Accesso negato", although no process holds them (Restart Manager lists none) and the user's own Brave was not touched. They are temp files of the throw-away profile; delete the folder after the next logon or reboot.

## Phase 2: installed on NERV (01/12/2026, afternoon)

Package versions installed in order: `6a61b90`, `54f58dc` (UI), `89bc908` (console), `5030d70` (install folder). Every step that changes the system had the user's consent in the session.

- **Step 12, install.** NERV's Windows account has no password, so `install.ps1` gained a fallback: an empty password registers the task with an interactive logon and an AtLogOn trigger (`528e1a7`, DEVIATIONS `Task 29 — Account Windows senza password`). Windows signs this account in automatically at boot.
  - The first run, launched from Claude's tool shell, ran inside its sandbox. The copy into `%LOCALAPPDATA%` was virtualized, and the task failed with `0x80070002`. This was diagnosed with Task Scheduler history, event 203.
  - The second run used the user's own terminal and worked: task Running, Run value, both shortcuts.
- **User requests after install.**
  - `54f58dc`: SIMULAZIONE/REALE switch, colours orange/purple, no rail STOP; "Stop bot" is the only STOP.
  - `5030d70`: install folder `C:\Users\SHC\Desktop\BotMercati` through `install.ps1 -Root`. A `BotMercati.home` marker identifies the folder. Data and webview2 were moved, and the old `%LOCALAPPDATA%\BotMercati` was removed. Verified live: the engine writes its log in the new `data\logs`.
- **Console window.** Under the interactive task the engine had a visible console. The user closed it twice, which ended the engine with `0xC000013A`. Fixed in `89bc908`: the engine calls `FreeConsole` when started with `--headless` on its own console. Verified: task-started engine, no window.
- **Step 13, real configuration.**
  - App password set by the user.
  - Bitvavo API key: view only, confirmed by e-mail, no-withdraw confirmation ticked. Test OK at 17:48 with capabilities clientOrderId, stopLimit, eurPairs and fetchMyTrades; 1440 candles per request.
  - Crypto budget 1.000 € (paper), Trend strategy on BTC/EUR and ETH/EUR, bot running. The daily decision so far is "prezzo sotto SMA200".
  - Backtest #1 (Trend, 3 years): CAGR −3,3 %, max DD −8,2 %, 92 trades. Live eligibility is 5/6; the 7 paper days are counting.
  - Telegram is N/A by the user's decision: notifications are read in the web UI.
- **Step 14, kill.** The user closed the engine's console window, which is equivalent to a kill (15:52:33). The desktop watchdog restarted it through the task in 4 s (15:52:37), with one `restart` entry and a clean reconciliation.
- **Step 15, shutdown and power-on.** `LastBootUpTime` stayed 28/11 because of Windows fast startup, so this was a shutdown with hybrid boot. At sign-in:
  - Run key → desktop `--tray` at 18:03:39;
  - watchdog → task at 18:03:44;
  - engine up at 18:03:47;
  - bot `running=true`, paper, not halted, data fresh;
  - one `Motore avviato dopo un arresto imprevisto` entry. The logoff ends the session's engine, and the reconciliation found nothing to change.

  The logon-trigger instance was then refused by IgnoreNew (`0x800710E0`, harmless).
- **Still open.** `08-tray.png` (optional). Eseguito/Ignora on a real stock suggestion during a Borsa session. 7 paper days before REALE can be considered: the user's decision, never Claude's.
