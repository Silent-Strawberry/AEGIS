# AEGIS ↔ KAIRA — Specifica Tecnica e Guida all'Integrazione

Questo documento descrive in dettaglio l'architettura, il contratto API HTTP/SSE, le garanzie di sicurezza e il protocollo operativo dell'integrazione fra **AEGIS** (bot quantitativo Rust in `src/kaira_ai.rs`, `src/live.rs`, `src/server.rs`) e **KAIRA** (host Kestrel locale `127.0.0.1:8765` + motore `127.0.0.1:8766`, con fallback OpenAI-compatibile per Ollama / LM Studio / vLLM).

> **Principio di separazione rigida**: **AEGIS** resta l'unico proprietario del calcolo quantitativo, della gestione del rischio, del paper/simulazione e dell'invio ordini ai broker (sempre con approvazione manuale). **KAIRA** opera esclusivamente come mente analitica *read-only* di supporto informativo e filtro di veto prudenziale sugli **acquisti**.

---

## 1. Architettura e Flusso Dati

```mermaid
flowchart LR
    AEGIS["AEGIS Bot & Server (:8791)"] -->|"1. Contesto macro + Radar + posizioni"| KAIRA_MOD["src/kaira_ai.rs"]
    KAIRA_MOD -->|"2a. GET /api/status + /api/settings/web"| KAIRA_HOST["KAIRA Host (:8765)"]
    KAIRA_MOD -->|"2b. POST /api/chat (SSE, sola lettura)"| KAIRA_HOST
    KAIRA_HOST -.->|"Fallback diretto / OpenAI-compat"| KAIRA_ENG["Engine (:8766 /v1)"]
    KAIRA_HOST -->|"3. Stream SSE + kaira_tool (web_search)"| KAIRA_MOD
    KAIRA_MOD -->|"4. Insight JSON + active_vetoes()"| LIVE["src/live.rs::propose()"]
    LIVE -->|"COMPRA su titolo vetato -> VETO-AI"| PROPOSTE["Proposte Conto Reale (VENDI mai bloccate)"]
```

---

## 2. Garanzie di Sicurezza e Isolamento

### 2.1 Isolamento del workspace e degli strumenti KAIRA
Ogni chiamata `POST /api/chat` inviata da AEGIS (`src/kaira_ai.rs::chat_sse`) disattiva esplicitamente tutti gli strumenti operativi, locali e mutanti di KAIRA:
- `"workspace": false` e `"ws_always_allow": false` — nessun accesso a file o comandi locali del workspace KAIRA;
- `"subagents": false` — nessun subagente spawnato;
- `"rag": false` — nessuna indicizzazione/lettura RAG esterna al prompt;
- `"custom_tools": false` e `"tool_builder": false` — nessuno strumento personalizzato o generazione di tool;
- `"prompt_refine": false` e `"hyper_compression": false` — nessuna riscrittura implicita del prompt;
- `"background": true` — priorità inferiore alle chat interattive dell'utente nella coda del motore KAIRA.

Solo `web_search` / `web_extract` (`"web": true` quando abilitato e disponibile) possono essere usati per verificare notizie finanziarie aggiornate.

### 2.2 Nessuna chiamata ad endpoint protetti o mutanti di KAIRA
AEGIS interroga **esclusivamente** endpoint informativi o la chat SSE (`GET /api/status`, `GET /api/settings/web`, `GET /api/models`, `POST /api/chat`, `GET :8766/health`, `GET /v1/models`, `POST /v1/chat/completions`) e **non chiama mai** le rotte protette da `X-KAIRA-Token` (`TokenRoutes` / `MutatingTokenRoutes` di KAIRA: `/api/workspace/*`, `/api/peers`, `/api/cluster`, `/api/engine/start`, `/api/engine/stop`, `/api/settings/web` POST, ecc.).

### 2.3 Protezione URL, API Key e Trade
- **URL allowlist (`is_safe_ai_url`)**: ammessi solo `https://...` oppure `http://` verso `127.0.0.1`, `localhost`, `::1` o reti private LAN/Tailscale (`192.168.*`, `10.*`, `100.*`).
- **Redazione chiavi (`config_public_json`)**: `api_key` non viene mai restituita alle API HTTP o alla UI (esposto solo `hasApiKey: bool`); la pulizia richiede esplicitamente `clearApiKey: true`.
- **Asimmetria Veti (`live::apply_ai_vetoes`)**: un veto AI (`veto_buy: true` o `bias: "VETO"`) trasforma `COMPRA` in `VETO-AI` (ignorato da `live::approve`), ma **non blocca mai** le proposte `VENDI` o gli stop di protezione.

---

## 3. Contratto API KAIRA (Verificato sul Sorgente KAIRA)

### 3.1 Endpoint utilizzati da AEGIS

| Ordine | Metodo & Percorso | Scopo in AEGIS | Timeout |
| :---: | :--- | :--- | :---: |
| 1 | `GET {base_url}/api/status` | Stato motore (`engine.state`, `engine.model_name`, `engine.model_id`, `engine.engine`, `engine.ctx`), `cluster.can_chat`, `app.version` | 2s |
| 2 | `GET {base_url}/api/settings/web` | Verifica disponibilità ricerca web (`enabled`, `ready`, `has_key`, `configured`, `chat_sources`, `providers`) | 2s |
| 3 | `GET {base_url}/api/models` | Fallback nome modello attivo (`active`) se assente in `/api/status` | 2s |
| 4 | `POST {base_url}/api/chat` | Streaming SSE dell'analisi JSON di mercato | `timeout_seconds` (120s) |
| F1 | `GET {engine_fallback_url}/health` | Probe diretto sul motore (`:8766`) se l'host UI non risponde | 2s |
| F2 | `GET {base_url}/v1/models` & `POST .../v1/chat/completions` | Fallback OpenAI-compatibile (Ollama, LM Studio, vLLM) | 2s / 120s |

### 3.2 Payload `POST /api/chat`
- `request_id`: univoco per ogni richiesta (`aegis-{epoch}-{seq}`), conforme al regex KAIRA `^[A-Za-z0-9_-]{1,64}$` per evitare conflitti `409` e permettere isolamento logico.
- `chat_id`: `aegis-{mercato_sanitizzato}` (`sanitize_id_part`, max 32 char `[A-Za-z0-9_-]`) per affinità di prefisso/KV-cache su `ClusterRouter`.
- `effort`: slider `10..100` (su Colibri KAIRA: `<40 = none`, `40..99 = high`, `100 = xhigh`).
- `max_tool_rounds` (1..10, default 2) e `max_calls_per_turn` (1..8, default 2).

```json
{
  "messages": [{ "role": "user", "content": "..." }],
  "effort": 30.0,
  "max_tokens": 4096,
  "web": true,
  "workspace": false,
  "ws_always_allow": false,
  "subagents": false,
  "rag": false,
  "custom_tools": false,
  "tool_builder": false,
  "prompt_refine": false,
  "hyper_compression": false,
  "background": true,
  "max_tool_rounds": 2,
  "max_calls_per_turn": 2,
  "request_id": "aegis-1796688000-1",
  "chat_id": "aegis-aegis_europa_toml"
}
```

### 3.3 Parsing dello Stream SSE
`parse_sse_stream` legge righe `data: ...` fino a `data: [DONE]` gestendo:
- Chunk incrementali: `choices[0].delta.content`.
- Eventi tool (`kaira_tool` / `tool`): estrazione query (`web_search` / `web_extract`), raccolta URL verificati (`results` / `sources` / `web_extract` finale) e registrazione non bloccante di eventuali avvisi (`id == "nokey"` o `"notools"` → `meta["web_warning"]`).
- Chiusura KAIRA (`evt.kaira`): `tok_s`, `elapsed_s`, `error` e **`cancelled: true`** (se il motore viene fermato durante la risposta, `SseResult.ok` diventa `false` e viene registrato errore/backoff).
- Sanitizzazione output: `strip_think_tags` → `is_garbled_text` (rileva loop di token/righe ripetute o caratteri corrotti) → `extract_json_object` (fenced JSON, trailing commas, scansione bilanciata e recovery parziale su `executive_briefing`).

### 3.4 Schema JSON atteso dal modello
```json
{
  "market_stance": "BULLISH | NEUTRAL | CAUTIOUS | BEARISH",
  "confidence": 0.0,
  "regime_hint": "RISK-ON | NEUTRALE | RISK-OFF | CRISI",
  "executive_briefing": "Sintesi operativa in italiano (max 3 frasi).",
  "macro_catalysts": ["..."],
  "risk_warnings": ["..."],
  "symbol_insights": [
    {
      "symbol": "TICKER",
      "bias": "BULLISH | NEUTRAL | BEARISH | VETO",
      "score": 0.0,
      "thesis": "Motivazione basata su dati e fonti verificate.",
      "catalysts": ["tag1"],
      "veto_buy": false
    }
  ],
  "sources": [{ "title": "...", "url": "https://..." }]
}
```

---

## 4. Veti AI, Auto-Trigger e Backoff Anti-Manutenzione

- **Trigger automatici (`should_auto_trigger`)** nei cicli del bot (`src/server.rs::bot_cycle`):
  1. Cambio di regime macro rispetto all'ultima esecuzione (`last_regime_seen != regime`, dopo `event_cooldown_seconds`, default 300s).
  2. Tensione Radar News & Spike `>= 50` oppure presenza di almeno 1 spike (`n_spikes > 0`, dopo `event_cooldown_seconds`).
  3. Analisi periodica dopo `min_interval_seconds` (default 900s).
- **Backoff esponenziale su errore/manutenzione**: se KAIRA è offline, occupato/fermo o restituisce output corrotto, `record_failure` imposta una pausa crescente: **60s → 120s → 240s → 480s → 900s (max 15 min)**, evitando di saturare log e thread nei cicli del bot. Appena un'analisi riesce, il contatore si azzera.
- **Veti nel conto reale (`live::propose`)**: i veti validi entro `insight_ttl_seconds` (default 3600s) convertono eventuali proposte `COMPRA` sul ticker interessato in `VETO-AI`.

---

## 5. Configurazione (`kaira_ai.json` ed Env)

File locale `kaira_ai.json` (ignorato da git; gestibile anche da UI **Impostazioni → KAIRA AI Mind**):
- `AEGIS_KAIRA_URL` (override di `base_url`)
- `AEGIS_KAIRA_ENABLED` (`1|true|yes|on` / `0|false`)
- `AEGIS_KAIRA_WEB_SEARCH` (`1|true|yes|on` / `0|false`)

---

## 6. Checklist di Riattivazione Post-Manutenzione KAIRA

Quando le modifiche al codice di KAIRA saranno terminate e vorrai riattivare l'integrazione:

1. Avvia KAIRA e verifica che il modello sia `Ready` su `http://127.0.0.1:8765`.
2. Assicurati che **AEGIS** sia in modalità **`SIMULAZIONE`**.
3. Nella dashboard AEGIS (**Impostazioni → KAIRA AI Mind**):
   - Spunta **`Abilita KAIRA AI Mind`** (lascia momentaneamente **spenta** `Analisi automatica nel ciclo del bot`).
   - Clicca **`Salva configurazione AI`** e poi **`Verifica connessione`**: deve mostrare `ONLINE` con modello attivo e `Web Search OK` (se configurata).
4. Esegui un test manuale dalla vista **Panoramica** (`Aggiorna analisi AI`) oppure **Analizza titolo** e verifica che il JSON strutturato e le fonti web vengano mostrati correttamente senza errori.
5. Solo dopo aver verificato il test manuale, abilita **`Analisi automatica nel ciclo del bot`** e salva.

---

## 7. Gap Analysis e Piano di Integrazione Completo (Collegamenti Mancanti)

Dall'audit statico incrociato tra **AEGIS** (`src/kaira_ai.rs`, `src/live.rs`, `src/server.rs`, `gui/views/*.js`) e **KAIRA** (`src/host/Api.cs`, `Engine.cs`, `WebTools.cs`) emergono **10 collegamenti mancanti o parziali**, ordinati per impatto operativo su sicurezza, affidabilità multi-mercato e qualità delle analisi:

| Priorità | # | Area | Stato Attuale | Collegamento Mancante / Fix Previsto |
| :--- | :-: | :--- | :--- | :--- |
| **P0** | 1 | `MindState` per-mercato | Stato isolato per mercato (`markets` + migrazione legacy) | **IMPLEMENTATO (lato AEGIS)**: `MarketMindState` & `active_vetoes(Some(market))` |
| **P0** | 2 | Contesto quantitativo single-ticker | `ticker_quant_json` + prompt strutturato | **IMPLEMENTATO (lato AEGIS)**: SMA200, RSI, Mom, Minervini/Buffett/VCP, Red Flags, P(su), VaR/CVaR, stop ATR |
| **P0** | 3 | UI dedicata `VETO-AI` e override tracciabile | Badge `VETO-AI`, TTL e override tracciato | **IMPLEMENTATO (lato AEGIS)**: `POST /api/kaira/veto/override`, `/restore`, UI in `Segnali` & `Conto Reale` |
| **P0** | 4 | Annullamento esplicito (`cancel`) | Flag cooperativo `CANCEL_REQUESTED` | **IMPLEMENTATO (lato AEGIS)**: `POST /api/kaira/cancel` azzera `RUNNING` e chiude lo stream (`clientGone`) |
| **P1** | 5 | Streaming stato/progresso live | Polling live 1s durante l'analisi | **IMPLEMENTATO (lato AEGIS)**: `GET /api/kaira/progress` (`web_search`, `tok/s`, nodo) + `gui/kaira.js` |
| **P1** | 6 | Routing `ClusterRouter` | Campi configurazione + `cluster_nodes` in `ChatRequest` | **IMPLEMENTATO (lato AEGIS)**: `clusterNodes` in `kaira_ai.json` e `Impostazioni` |
| **P1** | 7 | Memoria condivisa & ricerca KAIRA | Lettura read-only & allegato `memory` | **IMPLEMENTATO (lato AEGIS)**: `GET /api/kaira/memories`, `GET /api/kaira/research`, `defaultMemoryId/Part` |
| **P1** | 8 | Diagnosi post-mortem su Simulazioni & Backtest | Prompt dedicato `SYSTEM_PROMPT_POSTMORTEM` | **IMPLEMENTATO (lato AEGIS)**: `POST /api/kaira/postmortem` + bottone in `simulazioni.js` & `laboratorio.js` |
| **P2** | 9 | Snapshot compatto AEGIS → KAIRA | JSON read-only < 4 KB | **IMPLEMENTATO (lato AEGIS)**: `GET /api/ai/snapshot` |
| **P2** | 10 | Healthcheck & Audit efficacia veti | Check zero-network + ex-post `+5g/+20g` | **IMPLEMENTATO (lato AEGIS)**: check in `/api/reale/salute` + `GET /api/kaira/veto-audit` |

### Endpoint AEGIS Aggiunti per l'Integrazione
- `GET /api/kaira/progress` e `POST /api/kaira/cancel` — stato live della richiesta AI e annullamento cooperativo immediato.
- `POST /api/kaira/veto/override`, `POST /api/kaira/veto/restore`, `GET /api/kaira/veto-audit` — gestione UI dei veti per mercato, sblocco manuale tracciato e valutazione storica `+5g/+20g`.
- `GET /api/kaira/memories`, `GET /api/kaira/research` — consultazione read-only on-demand di memorie e ricerche KAIRA (bloccata con zero HTTP se `enabled: false`).
- `POST /api/kaira/postmortem` — analisi strutturata di simulazioni e backtest.
- `GET /api/ai/snapshot` — snapshot JSON compatto (`< 4 KB`) dello stato AEGIS per lettura esterna.

### Dettaglio Specifiche Tecniche (P0 → P2)

#### P0 — Critici per correttezza multi-mercato e controllo operativo
1. **Isolamento `MindState` e `active_vetoes(market)` per mercato** (`src/kaira_ai.rs`, `src/live.rs`):
   - *Problema*: oggi `MindState` conserva un solo `latest_insight`, un solo `last_regime_seen` e un solo `last_run_epoch`. Nel bot multi-mercato (`europa`, `usa`, `crypto`), l'analisi di Crypto sovrascrive l'insight e il regime di USA/Europa e fa scattare falsi cambi di regime tra mercati diversi.
   - *Soluzione*: indicizzare `MindState` per chiave mercato (`HashMap<String, MarketMindState>`), filtrare `active_vetoes(market)` sul mercato corrente e mostrare l'insight per mercato nella UI Panoramica/Segnali.
2. **Contesto quantitativo completo su Analisi Singolo Titolo** (`gui/views/analizza.js`, `src/server.rs`, `src/kaira_ai.rs`):
   - *Problema*: `askKaira` invia solo `{ m: market(), simbolo: s, web: true }`, quindi KAIRA risponde senza conoscere gli indicatori calcolati da AEGIS.
   - *Soluzione*: passare (o calcolare server-side in `build_kaira_context`) prezzo, distanze SMA50/SMA200, RSI(14), Momentum 20/60g, punteggi Minervini/Buffett/VCP, eventuali Red Flags, probabilità `P(su)`, VaR/CVaR e stop ATR nel prompt strutturato.
3. **UI dedicata `VETO-AI` con tesi, TTL e override manuale tracciato** (`gui/views/segnali.js`, `gui/views/reale.js`, `src/kaira_ai.rs`):
   - *Problema*: quando `apply_ai_vetoes()` trasforma un `COMPRA` in `VETO-AI`, la motivazione e la scadenza non sono visibili chiaramente in tabella né sbloccabili manualmente in caso di falso positivo.
   - *Soluzione*: esporre i veti attivi in `Segnali` / `Conto Reale` con badge `VETO-AI`, tesi sintetica, TTL residuo e azione `Sblocca veto (Override)` registrata nei log di audit (solo su conferma utente; `VENDI` resta sempre non bloccabile).
4. **Endpoint di annullamento esplicito `POST /api/kaira/cancel`** (`src/server.rs`, `src/kaira_ai.rs`, UI):
   - *Problema*: se una richiesta verso KAIRA impiega troppo tempo o blocca lo stato `RUNNING`, non esiste un comando per interromperla subito.
   - *Soluzione*: aggiungere `POST /api/kaira/cancel` in AEGIS che imposta un flag di cancellazione e lascia cadere la connessione HTTP in corso: KAIRA rileva `clientGone` sul socket e interrompe la generazione in sicurezza senza richiedere `X-KAIRA-Token` (che invece sarebbe necessario per `/api/chat/cancel`).

#### P1 — Potenziamento analisi, cluster e memoria
5. **Streaming stato/progresso live verso UI AEGIS**: esporre lo stato di avanzamento della richiesta (fase `web_search` con query in corso, token/s, nodo cluster attivo) via polling leggero o SSE invece di mostrare uno spinner statico per 120–180s.
6. **Routing `ClusterRouter` via `kaira_ai.json`**: supportare campi opzionali `cluster_nodes` e preferenze `node_name` / `node_local` in `ChatRequest` così da instradare analisi pesanti su nodo GPU remoto (es. `kay` 5090) o locale senza toccare KAIRA.
7. **Integrazione read-only Memoria e Ricerche KAIRA**: interrogare `GET /api/memories` e `GET /api/research` (sola lettura) e permettere di allegare `memory: {"id", "part"}` alle richieste `/api/chat` per fornire contesto storico persistente (es. note macro o report precedenti).
8. **Diagnosi Post-Mortem su Simulazioni e Backtest** (`gui/views/simulazioni.js`, `gui/views/laboratorio.js`): aggiungere un bottone dedicato che invii a KAIRA il riepilogo della simulazione/walk-forward (CAGR, Max Drawdown, Profit Factor, Win Rate, Sharpe, distribuzione regimi e peggiori trade) per ottenere una critica strutturata dei punti deboli.

#### P2 — Osservabilità bidirezionale e audit storico
9. **Endpoint compatto `GET /api/ai/snapshot` su AEGIS**: esporre uno snapshot JSON read-only sotto i 4 KB (regime Radar per mercato, posizioni aperte, PnL/DD, ultimi segnali e veti attivi) pronto per essere letto in futuro da un tool KAIRA → AEGIS.
10. **Check non bloccante in `/api/reale/salute` & Audit efficacia `VETO-AI`**: includere lo stato KAIRA come avviso informativo non bloccante nella salute del conto reale e registrare l'esito ex-post (rendimento a +5g/+20g dei titoli vetati) per misurare se i veti AI migliorano o frenano la strategia.

---

## 8. Nota di Separazione Repository

`src/kaira_ai.rs` e `INTEGRAZIONE_KAIRA.md` appartengono esclusivamente al repository **AEGIS** (`Silent-Strawberry/AEGIS`) e non devono mai essere inclusi in PR verso `JustVugg/colibri`.
