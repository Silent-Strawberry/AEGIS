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

## 7. Nota di Separazione Repository

`src/kaira_ai.rs` e `INTEGRAZIONE_KAIRA.md` appartengono esclusivamente al repository **AEGIS** (`Silent-Strawberry/AEGIS`) e non devono mai essere inclusi in PR verso `JustVugg/colibri`.
