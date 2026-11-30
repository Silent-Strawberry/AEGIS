# Deviations from the plan

## Task 6 — daily loss on budget (ruling)
Plan: `CheckHaltConditions` halts when `EquityEur <= DayStartEquityEur × (1 − DailyLossLimit)`.
Reality: spec 17.1 and the Global Constraints measure the 3 % daily loss on the market's bot budget, not on day-start equity.
Done: the rule is `DayStartEquityEur > 0 && EquityEur <= DayStartEquityEur - BudgetEur * DailyLossLimit` (ruling R-A1C1). Rule order unchanged; pinned test values (9700 triggers, 9701 does not) are unaffected.

## Task 7 — SMA200 half sale on the crossing day (ruling P03)
Plan: the held-position branch passed the SMA to `ExitRules.Evaluate` only on the crossing day, so the rule re-tested `Quote.Last < SMA`.
Reality: a live bounce above the SMA before evaluation would lose the exit for good, while backtests (Last = close) always fire it.
Done: `TrendAtrStrategy` calls `ExitRules.Evaluate` with NaN SMA (stops and take-profit only); if none fires and `crossed && BelowSmaSellFraction > 0` it returns the half sale without re-testing `Quote.Last`. `ExitRules` rule 4 unchanged. Extra test `BelowSma_CrossingDay_DoesNotRetestLivePrice` added.

## Task 8 — Rebalance never emits a zero buy (ruling P04)
Plan: the rebalance buy branch returned `Buy` with `Math.Min(target × total − v, CashEur)` unconditionally.
Reality: with no cash the amount is 0, and a zero buy makes `ledger.Buy` throw (qty 0).
Done: if the amount is `<= 0` the strategy returns None with reason "liquidità insufficiente per il ribilanciamento". The 290 € case still buys 110 €. Extra test `Rebalance_BuyWithNoCash_ReturnsNone`.

## Task 8 — PAC due buy on a losing position (ruling P05)
Plan: `Pac_BuysWhenNeverBoughtOrDue_NeverSells` only checked that a not-due PAC on a losing position does nothing.
Reality: the test did not prove that a due PAC still buys on a losing position.
Done: one line added to the pinned test (`last = Now.AddDays(-7)` with the `losing` position expects Buy). Test count of the pinned class unchanged.

## Task 8 — StrategyFactory parameter-range validation (ruling P06)
Plan: `StrategyFactory.Create` only checked missing params and unknown kind.
Reality: out-of-range parameters must be rejected before construction (Task 21 maps to 422 `invalid_request`).
Done: per-kind validation with the ruling's bounds and exact messages ("Parametri della strategia non validi: {campo} fuori dall'intervallo {min}–{max}" or "... {campo} non valido"). Constructors unchanged. Extra test `Factory_ValidatesParameterRanges`.

## Task 9 — Known client order id returns its current ack (ruling P07)
Plan: "A known id returns the stored ack" (the ack as created).
Reality: ids are never reused (spec 18.2); a known id in any stored state must return its current state, and a Cancelled id must never be re-opened.
Done: `Place` on a known id returns `OrderAck(id, "paper-"+id, current state, filled quantity, average fill price or null)` and creates/replaces nothing; `Cancel` on Filled/Cancelled returns the same current ack. Rejected orders are still not stored. Test `KnownId_ReturnsCurrentAck_CancelledNeverReopened`.

## Task 9 — Fills at the touch, capped by the limit (ruling P08)
Plan: fills happen at `LimitPrice`.
Reality: the bot sends marketable limits (ask×1.005 / bid×0.995); a real exchange fills at the touch, so filling at the limit would cost SIMULAZIONE ~0.5 % extra per trade.
Done: buy fills at `min(LimitPrice, Ask)`, sell at `max(LimitPrice, Bid)` (stop-limits too once triggered); fee, balance changes, fill-time balance re-check and `Fill.Price` use that price; the place-time balance check stays at `LimitPrice`. Test `Fills_AtTouchCappedByLimit` (buy limit 50 500, ask 50 000 fills at 50 000).

## Task 10 — zero-quantity orders dropped silently (ruling P04)
Plan: steps 1 and 2 computed the quantity and sent every order to `rm.Check`, then filled it.
Reality: a stale pending buy with no cash left (`spend` 0) or a sell with no position or quantity 0 reached `ledger.Buy(qty 0)`, which throws (Task 4), or dereferenced a missing position.
Done: the quantity is computed before the risk check. A buy with `spend <= 0` or `qty <= 0`, and a sell with no position or `qty <= 0`, are dropped: no `rm.Check`, no `BacktestTrade`, not counted in `refused` or `ordersToday`. Test `ZeroQuantityOrders_DroppedSilently`.

## Task 10 — fee deductibility from TaxRates.FeesDeductible (ruling P09)
Plan: buy fill `ledger.Buy(c.Time, qty, qty × price + (category == Crypto ? 0 : fee))`.
Reality: deductibility is defined once in `TaxRates.FeesDeductible` (Task 4, spec 10), which is also false for `EmtEuro`.
Done: `ledger.Buy(c.Time, qty, qty × price + (TaxRates.FeesDeductible(inst.TaxCategory) ? fee : 0m))`. Financial and Crypto results are unchanged; an EmtEuro buy fee no longer enters the cost basis. Test `EmtEuro_BuyFeeNotInCostBasis` (41,60 € instead of 0).

## Task 10 — realization date is the candle's UTC date (ruling P10)
Plan: `Realization` date `MarketCalendar.LocalDate(inst.Venue, c.Time)`.
Reality: NYSE candles at UTC midnight of their trading date map to the previous New York day (D−1), so a mixed Milan/NYSE run recorded realizations out of date order and `TaxLedger.Record` threw.
Done: the date is `DateOnly.FromDateTime(c.Time.UtcDateTime)`; `MarketCalendar` is not used by the backtester. Test `MixedMilanNyse_SameDaySales_RecordInDateOrder`.

## Task 10 — WinRate walk never divides by zero (ruling P11)
Plan: every Sell counts as a closed trip with `avgCost = cost / qty`.
Reality: an out-of-sample segment can start with a sell of a position bought in-sample (tracked quantity 0), which threw `DivideByZeroException`.
Done: a sell with tracked quantity 0 counts only in `TradeCount`; otherwise it counts in the WinRate denominator, then `sold = min(Qty, qty)` reduces quantity and cost (both never below 0). Tests `WinRate_SellWithNoTrackedQuantity_OnlyInTradeCount` and the pinned `InSampleFraction_SplitsStatsAndTrades`.

## Task 10 — backtest without FX (ruling P12)
Plan: spec 5 ("Plusvalenze su titoli in valuta calcolate in euro ai cambi delle date di acquisto e vendita") and spec 10 ("Conversione in euro ai cambi BCE delle date di acquisto e vendita") require EUR conversion at ECB rates on the purchase and sale dates.
Reality: v1 has no FX history: the ECB client (Task 15, `EcbFx`) keeps only recent rates (`eurofxref-hist-90d.xml`), so a multi-year backtest cannot convert USD prices.
Done: prices are not converted. For each distinct non-EUR `Instrument.Currency` (OrdinalIgnoreCase, instrument order) the result carries, right after the few-data warning, `"Prezzi in {cur} non convertiti in euro: capitale, rendimenti e tasse ignorano il cambio (stima approssimata)."`. Test `NonEurCurrency_WarnedOnce_AfterFewData`.

## Task 10 — buy-and-hold counts unallocated capital as cash (ruling P13)
Plan: `bhEquity = Σ bhQty × last close`.
Reality: with instruments starting on different dates the curve started too low and jumped, inflating the buy-and-hold CAGR.
Done: `bhEquity` adds `InitialCapitalEur / Instruments.Count` as cash for every instrument whose first candle is after the date. Test `BuyAndHold_LaterInstrumentCapitalHeldAsCash`.

## Task 10 — buy-and-hold trades stay private (ruling P14)
Plan: "one BacktestTrade each" for the buy-and-hold purchases, without saying where they go.
Reality: the pinned tests require `Trades` and `Stats.TradeCount` to hold only the strategy's orders.
Done: buy-and-hold trades live in a private list used only for `BuyAndHoldStats` (the in-sample ones); they never enter `Trades`, `Stats` or `OutOfSample`. Asserted in `BuyAndHold_LaterInstrumentCapitalHeldAsCash` (`BuyAndHoldStats.TradeCount` 2, `Trades` empty).

## Task 10 — non-protective sells capped at MaxOrderEur, quantities floored (ruling C01 + controller refinement)
Plan: sell quantity `pos.Quantity × SellFraction`; buy quantity `spend / (price × (1 + fee))`.
Reality: `rm.Check` refuses any non-protective order above `MaxOrderEur` (spec 17.1: the 500 € cap is per order), so a TakeProfit tranche, SMA200 half sale or trim above the cap was refused and the position never reduced. In `System.Decimal`, `(500 / p) × p` can overshoot 500 by about 1e-26 (e.g. p = 50,0137), so an order sized exactly at the cap was still refused; with FeeRate 0 the buy formula overshoots the same way.
Done: non-protective sells use `qty = Math.Min(qty, Math.Round(MaxOrderEur / price, 10, MidpointRounding.ToZero))`; stop exits (`StopExit`) are never capped; the rest of a one-shot signal is not chased. Buys use `qty = Math.Round(spend / (price × (1 + fee)), 10, MidpointRounding.ToZero)`. When a cap reduced an executed sell, the warning `"Vendite ridotte al massimo per ordine"` follows the "Ordini rifiutati" warning. Tests `RebalanceSell_CappedAtMaxOrderEur_RestStaysHeld`, `StopExit_NeverCapped`, `OrdersAtCap_ZeroFee_FlooredNotRefused`.

## Task 10 — taxes are withdrawals for halt checks (ruling C02)
Plan: tax taken out of cash (Amministrato withholding at each sale, Dichiarativo `cash −= TaxForYear` at year end) lowered the equity seen by `CheckHaltConditions` while `dayStart` and `peak` stayed put.
Reality: a tax payment is a withdrawal, not a trading loss; spec 17.1's halts measure trading results. A year-end tax above 3 % of the budget halted the bot on 31/12 and refused every entry for the rest of a multi-year run.
Done: every tax payment lowers `cash`, `dayStart` and `peak` by the same amount (one `PayTax` helper), before that day's `CheckHaltConditions`. Test `TaxPayments_DoNotTriggerHalt` (Dichiarativo 330 € on 31/12 then an entry on 03/01; Amministrato 390 € withheld then a later entry; no "Blocco di rischio").

## Task 10 — OOS win rate seeded with in-sample positions (ruling C03)
Plan: `Performance.Compute(curve, trades, exposure)`; the out-of-sample WinRate walk started empty, so sells of positions bought in-sample were not closed trips (ruling P11) and OOS WinRate was often 0.
Reality: those sells are real closed trips of the out-of-sample segment.
Done: backward-compatible contract addition `Performance.Compute(curve, trades, exposure, IReadOnlyList<BacktestTrade>? priorTrades = null)`; prior trades only seed the per-symbol qty/cost of the WinRate walk and are never counted in TradeCount or WinRate. The backtester passes the in-sample trades when computing `OutOfSample`. Tests `WinRate_PriorTradesSeedPositions_NotCounted` and `OutOfSampleWinRate_SeededWithInSamplePositions` (OOS WinRate 1, TradeCount 1).

## Task 12 — section defaults live on each section class (ruling P15)
Plan: defaults were set in `AppConfig`'s initializer.
Reality: Task 13 builds a bare `new SecuritySettings { ... }` and expects `LanPort` 8791, and a partial JSON section must keep its defaults.
Done: every default is a property initializer on its own section class (`CryptoSettings`, `StockSettings`, `TaxSettings`, `NotifySettings`, `EmailSettings`, `SecuritySettings`, `PaperSettings`); `AppConfig` only does `new()` per section. System.Text.Json default `Replace` handling: JSON lists replace default lists. Test `PartialSection_KeepsSectionDefaults_ListsReplace`.

## Task 12 — IClock from DI everywhere (ruling P16)
Plan: not stated; a local `clock` could be passed to constructors.
Reality: test hosts swap `IClock` through DI and `configure` runs last.
Done: `EngineHost.Build` registers `AddSingleton<IClock, SystemClock>()` and keeps no local clock variable; later clock consumers are registered by factories resolving `IClock` from the container.

## Task 12 — AllowNonEurPairs kept but unsupported (ruling P17)
Plan: contract member `CryptoSettings.AllowNonEurPairs`.
Reality: PaperExchange, EUR risk limits and equity/tax maths assume `*/EUR`.
Done: member kept (default false) with the comment `// Non supportato in questa versione: ignorato`; Task 21 rejects any non-`/EUR` watchlist symbol regardless of the flag.

## Task 12 — log rotation touches only engine logs (ruling P18)
Plan: delete the oldest files beyond `maxFiles` after a roll.
Reality: the desktop writes `desktop-*.log` into the same folder.
Done: only `engine-yyyyMMdd(-N)?.log` names are listed, parsed and pruned (newest `maxFiles` by (date, N)); other names are never deleted. Pruning runs at construction and whenever a file is opened (day change or size roll); IO errors are swallowed. Tests `Rotation_PrunesOnlyEngineLogs_Newest_MaxFiles`, `SizeRoll_CreatesNumberedFile`.

## Task 12 — missing config falls back to .bak (controller ruling)
Plan: a corrupt `config.json` is renamed away and `.bak` is loaded into memory only.
Reality: if the engine restarted before any Save, `config.json` was missing and Load silently returned defaults.
Done: in the missing-file branch, a parsable `config.json.bak` is loaded with the same backup warning; without a `.bak` the defaults load with no warning. Transient IO errors are retried (100/200/400 ms) and never treated as corruption (only an empty file or invalid JSON is; for secrets only CryptographicException/JsonException). Test `AfterCorruptLoad_NextRestartStillLoadsBackupWithWarning`, `Load_LockedFile_RetriesAndLoadsNormally`.

## C04 — invalid quote blocks every order, protective included (controller ruling)
Plan: Task 6 refused an empty book (bid or ask 0) only for non-protective orders; StopExit and EmergencyStop were exempt.
Reality: for a protective Sell, MarketableLimitPrice(Sell, quote) gives a limit of 0 (or close to it) when the bid is 0, and a sell limit at about 0 behaves like a market sell that would fill at the bottom of a flash crash.
Done: RiskManager.Check now refuses ANY order (protective included) with "quotazione non valida" when Bid <= 0, Ask <= 0, Ask < Bid or Last <= 0, right after the stale-data and clock-skew checks and before the IsProtective early return. The old non-protective-only empty-book check is removed. The emergency stop already resting on the exchange stays in place and protects the position meanwhile. Tests `EmptyBook_RefusesEntry`, `InvalidQuote_BlocksProtectiveToo`.

## Task 13 — LanAuth takes IClock from DI (ruling P16)
Plan: `LanAuth(IClock)` registered with a clock.
Reality: test hosts replace `IClock` in `configure`, which runs last; a captured clock would ignore the replacement.
Done: `services.AddSingleton(sp => new LanAuth(sp.GetRequiredService<IClock>()))`.

## Task 13 — Cache-Control no-store exact match (ruling P19)
Plan: `no-store` on `/`, `/index.html`, `/api/*`.
Reality: a prefix match on `/` would also hit static files and break Task 23's `no-cache` assertion on JS modules.
Done: set only when `path == "/"`, `path` equals `/index.html` (ordinal ignore case) or `StartsWithSegments("/api")`; every other path is left untouched.

## Task 13 — SecuritySettings defaults (ruling P15)
Plan: LanPort default might need a change in Task 13.
Reality: `SecuritySettings.LanPort = 8791` is already a property initializer from Task 12.
Done: no change; the `ListenEndpoints` test uses bare `new SecuritySettings { ... }` unchanged.

## Task 14 — Backup takes IClock from DI (ruling P16)
Plan: `Backup(db, paths.Backups, clock)` with a captured clock.
Reality: test hosts replace `IClock` in `configure`, which runs last; a captured clock would ignore the replacement and the backup date would not follow the FakeClock.
Done: `services.AddSingleton(sp => new Backup(sp.GetRequiredService<Db>(), paths.Backups, sp.GetRequiredService<IClock>()))`.

## Task 14 — Journal query tie-breaker (ruling P20)
Plan: `JournalRepository.Query` ordered by `time_ms DESC`.
Reality: entries with the same timestamp came back in a plan-dependent order; Task 22 needs the newest `restart` row deterministically.
Done: `ORDER BY time_ms DESC, id DESC` (id is AUTOINCREMENT insertion order). Test `Journal_SameTimestamp_NewestInsertFirst`.

## Task 14 — SuggestionRepository.GetByKey (ruling P21)
Plan: only `Add` (INSERT OR IGNORE returning the existing id) dedups suggestions by key.
Reality: Task 19 must look a suggestion up by its key before creating one.
Done: added `public StockSuggestion? GetByKey(string key)` (SELECT on the UNIQUE `key`, null when absent); `Add` keeps its backstop behaviour. Asserted inside the existing suggestions test.

## Task 15 — Market clients take IClock from DI (ruling P16)
Plan: `MarketDataHub`, `YahooStockData` and `EcbFx` built with a captured clock.
Reality: test hosts replace `IClock` in `configure`, which runs last; a captured clock would ignore the FakeClock.
Done: every consumer is registered with `sp => new X(..., sp.GetRequiredService<IClock>(), ...)`; `IFxRates` resolves to the `EcbFx` singleton. Test `EngineHost_ResolvesMarketServices_WithTheClockFromDi`.

## Task 15 — EurPerUnitAsync is the documented throwing exception (ruling P22)
Plan: "data clients never throw to the caller except `OperationCanceledException`".
Reality: `IFxRates.EurPerUnitAsync` must keep the pinned `InvalidOperationException("Cambio BCE non disponibile per …")` when no rate exists within 7 days. No behaviour change.
Done: the rule now reads "…and `IFxRates.EurPerUnitAsync`, which throws `InvalidOperationException` when no rate exists within 7 days"; XML doc on the interface says so. Consumers (Tasks 19, 21) catch it and skip the work or show `—`. A failed ECB download is logged and ends in the same exception.

## Task 15 — Stooq CSV parser is line-ending agnostic (ruling P23)
Plan: CSV parsed without stating the line-ending style.
Reality: `core.autocrlf=true` gives the fixture CRLF endings and real Stooq answers are CRLF.
Done: `StringReader.ReadLine()` + `Trim()`; blank lines, the `Date` header and `No data` skipped; `ParseExact("yyyy-MM-dd")` and invariant `decimal.Parse` on trimmed fields; malformed rows skipped. Test `Stooq_ParserIgnoresLineEndings_SkipsMalformedAndNoData` covers CRLF, LF and CR. The ECB XML and Yahoo JSON parsers are line-ending independent (XDocument/JsonDocument); the CRLF ECB case is tested too.

## Task 15 — Only finite, positive candles leave the clients
Plan: Yahoo skips rows with any null.
Reality: Indicators are NaN-sticky; a zero or negative price would poison them as well. A null volume (valid for some instruments) should not drop an otherwise good bar.
Done: Yahoo and Stooq drop rows whose open/high/low/close is missing or not positive (a partly bad Yahoo row is logged once per symbol); a missing or negative volume becomes 0. Test `Yahoo_BadRows_DroppedAndGarbageNeverThrows`.

## Task 15 — FakeHttpHandler.Requests is a snapshot IReadOnlyList (controller ruling)
Plan: `Requests` is a `List<HttpRequestMessage>`.
Reality: the handler may be hit from several tasks; a live list would race.
Done: `Requests` returns a thread-safe snapshot `IReadOnlyList<HttpRequestMessage>`; planned consumers only use Count/Select/Last/indexing.

## Task 15 — history cache keyed by symbol and range (controller ruling)
Plan: at most one request per 60 s per symbol and kind.
Reality: a cached short range cannot serve a later, longer `from`.
Done: the Yahoo history cache key is symbol + range; the quote cache is per symbol.

## Task 15 — hub delivers every alert despite throwing subscribers
Plan: events raised outside the lock.
Reality: the stale state is recorded before delivery, so a throwing subscriber would lose an alert that is never re-raised.
Done: `Alert` is raised before `QuoteChanged`; each handler is invoked separately, all items are delivered, then the single exception (or an AggregateException) is rethrown. Test `ThrowingSubscribers_DoNotLoseAlerts_ThenRethrow`.

## Task 15 — "market" HttpClient rotates connections
Plan: plain named client.
Reality: singletons keep their client for the whole process, so the factory never rotates the handler (stale DNS in a 24/7 engine).
Done: `ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = 5 min })`.
