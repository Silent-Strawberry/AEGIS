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

## Task 16 — ccxt 4.5.94 C# API differences
Plan: the Step 1 member list (Object Browser).
Reality (reflection on the installed 4.5.94; the package ships no XML docs): `BaseExchange.DynamicallyCreateInstance(string, object, bool, bool)` exists and returns the lowercase class (`ccxt.bitvavo : ccxt.Exchange : ccxt.BaseExchange`; the PascalCase `ccxt.Bitvavo` is a subclass of it), so the `Activator` fallback is not needed. `FetchOHLCV`, `FetchBalance` and `FetchTime` are declared on `BaseExchange`, the order/ticker/book methods on `Exchange`; all are virtual and overridden per exchange. `LoadMarkets()` takes no arguments (no reload flag). Params are `IDictionary<string, object>`. `precisionMode` and `timeout` are `object` (boxed Int64; `precisionMode` is 4 for all seven catalog exchanges); `options` is a `ConcurrentDictionary<string, object>`. `has` and `features` are `Dictionary<string, object>` holding boxed bool, `"emulated"` or null; `features["spot"]["createOrder"]` is a nested `Dictionary<string, object>`. Ticker, OrderBook, OHLCV, Trade, Fee, Order, Balances, MarketInterface, Precision, Limits and MinMax are structs with nullable fields (`double?`, `long?`, `Precision?`, `Limits?`, `MinMax?`, `Fee?`). `symbol` parameters are annotated non-nullable although they default to null. Exceptions: `NetworkError : OperationFailed : BaseError` (RequestTimeout, ExchangeNotAvailable, DDoSProtection, RateLimitExceeded, InvalidNonce, OnMaintenance); `ExchangeError : BaseError` (AuthenticationError, InvalidOrder → OrderNotFound, InsufficientFunds, BadRequest, NotSupported …); `BadResponse`, `NullResponse` and `CancelPending` are OperationFailed but not NetworkError. Offline `has`: `cancelOrderWithClientOrderId` is null on all seven (the base method sends `CancelOrder("", symbol, {clientOrderId})`), `fetchClosedOrders` is null on Bitvavo and Bitstamp and "emulated" on Binance, `fetchTime` is null on Bitstamp. Bitvavo's `FetchOrder` and `cancelOrderRequest` read `params["clientOrderId"]` and send `orderId` only without it (IL string scan). `Exchange.FetchOrderWithClientOrderId` also exists. Offline `features.spot.fetchOHLCV.limit`: bitvavo 1440, myokx 300, kraken 720, coinbase 300, bitstamp 1000, binance 1000 (as the catalog), onetrading 5000 (the catalog keeps the brief's 500).
Done: our types are unchanged; the calls are adapted: `Convert.ToInt32(precisionMode)`, `symbol!` where ccxt's null means "all markets", the 24 h reload is `loadMarkets(true)` then `LoadMarkets()`. `FindOrderAsync` keeps the brief's `FetchOrder("", symbol, {[ParamName] = id})` rather than `FetchOrderWithClientOrderId`, because Coinbase's param is `client_order_id`.

## Task 16 — Bitvavo smoke test reported as skipped (ruling P24)
Plan: `[Fact]` with an early `return` when `BOTMERCATI_LIVE_TESTS` is not "1".
Reality: that test passes vacuously (a test that asserts nothing).
Done: `LiveFactAttribute : FactAttribute` sets `Skip = "Test manuale su dati pubblici Bitvavo: imposta BOTMERCATI_LIVE_TESTS=1"` unless the variable is "1"; `[LiveFact]` on `BitvavoPublic_BtcEur`, the return line is removed, the assertions are unchanged. A normal `dotnet test` reports 1 skipped. Step 8 (the live run) was not executed in this task (dispatch: no public market data needed).

## Task 16 — FakeExchange behaviours pinned (ruling P25)
Plan: Step 6 (fills, FailNext, defaults).
Reality: Task 17's restart and STOP tests need unchecked balances, a base/quote split, a candle filter and defined cancel results.
Done: balances are never checked or reserved, a missing key counts as 0 and may go negative; `Fill` buy `quote −= qty × price + fee`, `base += qty` (sell the reverse); `GetDailyCandlesAsync` returns `Candles[symbol]` with `Time >= since` ordered by time (absent symbol → empty list); `CancelOrderAsync` always appends to `Cancelled`, cancels Open/PartiallyFilled (FilledQuantity kept), returns a terminal order's current ack, and `Rejected "ordine non trovato"` for an unknown id. Also: `ExchangeOrderId` is `"fake-" + id`; a stop-limit refused for the capability is not stored (FindOrderAsync → null); a scripted failure is thrown before the call is recorded in `Placed`.

## Task 16 — FindOrderAsync returns null only after closed orders were checked (ruling P26)
Plan: `FetchOrder` by client id, `OrderNotFound` → continue; scan open and (if supported) closed orders; not found → null.
Reality: Bitvavo has no `fetchClosedOrders`; a refused lookup followed by an open-only scan would answer "no such order" for a filled order, and the bot would send it again.
Done: `closedChecked` is set by `OrderNotFound` or by a successful closed scan (`FetchClosedOrders(symbol, now − 7 d)`); otherwise `ExchangeException("impossibile verificare l'ordine {id} su {exchange}", transient: false)`. FetchOrder network errors throw transient, other errors log a warning and fall through to the scan; scan errors throw (network transient, others not). Also: a `FetchOrder` answer carrying a different clientOrderId is not trusted; for OKX the closed scan also runs the `trigger = true` variant (algo stops). Test `FindOrder_NullOnlyAfterClosedOrdersChecked`.

## Task 16 — limit orders never carry a StopPrice (ruling P27)
Plan: one place path with an optional stop param.
Reality: `PaperExchange` rejects a buy with a StopPrice, and a stop param on a live limit order turns it into a stop order.
Done: `PaperExchangeAdapter.PlaceLimitOrderAsync` places `order with { StopPrice = null }`; `CcxtExchangeAdapter.PlaceLimitOrderAsync` never adds the stop param (only `PlaceStopLimitOrderAsync` adds `[stopParam] = (double)StopPrice`). Asserted in `Place_ClientIdAndStopParams_OutcomesNeverThrow`.

## Task 16 — paper adapter ignores bad quotes and reports fill-time rejections (ruling P74)
Plan: `OnQuote` = `paper.OnQuote` + drain fills; `FindOrderAsync` from open orders and stored fills.
Reality: `PaperExchange.OnQuote` trusts quotes; `Restore` keeps only open orders, and a fill-time "saldo insufficiente" drops the order silently with no fill.
Done: quotes with Last, Bid or Ask ≤ 0 are not fed to `PaperExchange`. The adapter diffs the open orders around each quote and records terminal orders (Filled, Cancelled, fill-time Rejected) in the kv state as `closedOrders` (dropped after 90 days, like fills). `FindOrderAsync` answers from them: a fill-time rejection is `OrderAck(id, "paper-" + id, Rejected, 0, null, "saldo insufficiente al momento dell'esecuzione")`. Place and cancel of a known terminal id return its ack without touching `PaperExchange`, so ids are never reused after a restart either (Task 9 P07). Test `BadQuotesIgnored_TerminalStatesFoundAfterRestart`.

## Task 16 — non-positive limit or stop price throws (ruling C04)
Plan: a definite refusal is a Rejected ack.
Reality: a sell limit at or near 0 behaves like a market sell and would fill at the bottom of a flash crash.
Done: `PlaceLimitOrderAsync` and `PlaceStopLimitOrderAsync` of both adapters throw `ArgumentOutOfRangeException` synchronously when `LimitPrice <= 0`, or `StopPrice <= 0` when a stop is set, before the keys check, any ccxt call or `PaperExchange.Place`. Tests `PlaceLimit_NonPositivePrice_Throws` in `CcxtExchangeAdapterTests` and `PaperExchangeAdapterTests`.

## Task 16 — unreadable order answers are "esito incerto"
Plan: `NetworkError` (incl. `RequestTimeout`) → Pending "esito incerto: …"; `InvalidOrder`/`InsufficientFunds`/`AuthenticationError`/other non-network `BaseError` → Rejected.
Reality: ccxt's `BadResponse`, `NullResponse` and `CancelPending` are OperationFailed, not NetworkError: the request may have reached the exchange (order accepted, answer unparsable). The same holds for a non-ccxt exception (`HttpRequestException`, a parse error). Reporting them as Rejected would let the bot resend an order that may exist.
Done: place and cancel map every `OperationFailed` and any non-ccxt exception to Pending "esito incerto: <type>: <message>"; a specific ccxt `ExchangeError` subclass (and `OrderNotFound` → "ordine non trovato" on cancel) stays Rejected. The bare `ExchangeError` is also uncertain: see "ccxt catch-all ExchangeError is esito incerto". Tests `Place_ClientIdAndStopParams_OutcomesNeverThrow`, `Cancel_OutcomesNeverThrow`.

## Task 16 — a cancel answer without a final status maps to Cancelled
Plan: the cancel bullet lists only the error mappings; the result of a successful call is not specified.
Reality: many exchanges answer a cancel with just the order id (Bitvavo `{orderId}`, OKX `{ordId|algoId, sCode}`), so ccxt's `status` is null (Pending in `ToAck`) or still "open".
Done: when `CancelOrder`/`CancelOrderWithClientOrderId` returns without an exception, a Pending, Open or PartiallyFilled ack becomes Cancelled (FilledQuantity kept, `ExchangeOrderId` falls back to the id we sent); a terminal status (Filled, Cancelled, Rejected) from the answer is kept. Test `Cancel_OutcomesNeverThrow`.

## Task 16 — ext- orders are cancelled by exchange id
Plan: cancel by the exchange id from `orders.GetByClientId(…)`, else by client id.
Reality: an order the bot did not place is reported as `"ext-" + exchange order id` (Task 17 rule); it has no order row, and sending `"ext-…"` as a client id would address nothing.
Done: `CancelOrderAsync("ext-<id>", …)` calls `CancelOrder(<id>, symbol)` directly. Test `Cancel_OutcomesNeverThrow`.

## Task 16 — candle rows with non-finite or non-positive values skipped
Plan: `ToCandles` skips rows with a null.
Reality: `Convert.ToDecimal(double)` throws on NaN/∞, and a zero price poisons the indicators (Task 15 precedent).
Done: rows are also skipped when a value is non-finite, a price ≤ 0 or the volume < 0; non-finite ticker, book and trade values count as missing.

## Task 16 — CcxtExchangeAdapter test seam and extra tests
Plan: only mapping, catalog, paper and FakeExchange tests; the live adapter is checked by the opt-in smoke test.
Reality: the order paths (C04, P26, P27, "esito incerto", OKX trigger stops, our-id resolution, Bitvavo per-symbol fills) could not be tested without a network.
Done: an `internal` constructor takes a `ccxt.Exchange` (InternalsVisibleTo is already present). New `tests/BotMercati.Tests/Engine/CcxtExchangeAdapterTests.cs` (7 tests since fix round 1) with an offline `ScriptedCcxt : ccxt.Exchange` that overrides every call the adapter makes, and `OfflineOkx : ccxt.myokx` (the real request builder, `fetch` overridden, urls at http://127.0.0.1:9); placeholder credentials are never sent. The Step 7 filter now counts 20 tests (16 + the paper C04 test + the P74 test + the two fix-round-1 tests in ExchangeLayerTests and CcxtMappingTests).

## Task 16 — OKX emergency stops are spot trigger algo orders (review fix)
Plan: the stop param is `StopParamName(has, features)`: `stopLossPrice` when `features.spot.createOrder.stopLossPrice` is true; OKX stops are listed and cancelled with `params["trigger"] = true`.
Reality: on `myokx` that feature is true, and ccxt 4.5.94 then sends POST `/api/v5/trade/order-algo` with `ordType "conditional"` and `tdMode "cross"` (margin mode on SPOT). The `trigger = true` listings and lookups query `ordType=trigger`, so the stop was never found and Task 17 would have placed duplicate stops. Also, ccxt's `parseOrder` leaves `clientOrderId` empty for algo orders: the id is only in `info.algoClOrdId`. Single OKX limit orders go to `/api/v5/trade/batch-orders` (a batch of one) with `tdMode "cash"`. All of this was observed offline on the real `ccxt.myokx` request builder, with `fetch` overridden and every url pointed at http://127.0.0.1:9.
Done: with `profile.StopsAreTriggerOrders` (OKX) a stop-limit is placed with `triggerPrice` (`ordType "trigger"`), `tdMode = "cash"` and `algoClOrdId` = our id without dashes, sent explicitly. The normal `clientOrderId` param stays, so ccxt does not inject its broker `clOrdId`/`tag`. Capability detection is unchanged: StopLimit is still `StopParamName(...) != null`. Order matching (FindOrderAsync's FetchOrder check, the open/closed scans and the our-id resolution of open orders) uses `CcxtMapping.ClientIdOf(order)` = `clientOrderId`, else `info.algoClOrdId`. Test `Okx_EmergencyStop_IsSpotTriggerAlgoOrder_SeenByListingAndLookup` asserts:
- the placement body: `ordType` trigger, `tdMode` cash, `algoClOrdId`, `triggerPx`, `orderPx`, and no `slTriggerPx`;
- the listing URL `orders-algo-pending?…ordType=trigger`;
- the lookup URL `order-algo?…algoClOrdId=…`;
- a plain limit's `tdMode` cash;
- that every captured URL starts with http://127.0.0.1:9/.

## Task 16 — ccxt catch-all ExchangeError is esito incerto (controller ruling)
Plan: `InvalidOrder`/`InsufficientFunds`/`AuthenticationError`/other non-network `BaseError` → Rejected.
Reality: ccxt 4.5.94 maps Bitvavo errorCode 101 ("Unknown error. Operation may or may not have succeeded") to the bare `ccxt.ExchangeError`. Rejected would let the bot send again an order that may exist (spec 18.2: look an order up before sending it again).
Done: in place and cancel, an exception whose exact type is `Cx.ExchangeError` gives Pending "esito incerto: ExchangeError: …". Its subclasses keep their mapping: InvalidOrder, InsufficientFunds, AuthenticationError and PermissionDenied stay Rejected, and on cancel OrderNotFound stays "ordine non trovato". FindOrderAsync is unchanged (P26: a refused lookup falls through to the scans). Tests `Place_ClientIdAndStopParams_OutcomesNeverThrow`, `Cancel_OutcomesNeverThrow`.

## Task 16 — FakeExchange refuses what the adapters refuse (controller ruling)
Plan: FakeExchange accepts any order and rejects a stop-limit only when `!Capabilities.StopLimit`.
Reality: both real adapters throw on a limit or stop price ≤ 0 (C04) and refuse a stop-limit without StopPrice. A fake that accepts those would let Task 17 tests pass on orders the real bot can never send.
Done: both FakeExchange place methods call `OrderPriceGuard.Check` synchronously, before `Placed` records the call. A stop-limit with `StopPrice == null` is `Rejected "stop-limit non supportato da {id}"` and is not stored. Test `FakeExchange_RefusesWhatTheAdaptersRefuse`.

## Task 16 — ticker and book values ≤ 0 count as missing (controller ruling)
Plan: `ToQuote`: bid/ask fall back to `last`, `last` to `close`; `ToBookTop`: best = first level.
Reality: a 0 or negative bid, ask or level is not a price; passing it on breaks C04 (a limit computed from it) and P73.
Done: `ToQuote` treats a value ≤ 0 like null and then applies the same fallback, so a bid of 0 becomes `last`. With nothing valid left it throws the existing `ExchangeException("ticker vuoto per …", transient: true)`. `ToBookTop` drops a level whose price or amount is ≤ 0. A side with no valid level throws the existing "book vuoto" error. Test `NonPositiveTickerAndBookValues_TreatedAsMissing`.

## Task 16 — adjustForTimeDifference has no effect on Bitvavo
Plan: the client config sets `options.adjustForTimeDifference = true` for every exchange.
Reality: in ccxt 4.5.94 only some exchanges load the time difference in `fetchMarkets` (OKX does). Bitvavo's `FetchMarkets` calls only `publicGetMarkets`/`parseMarkets` (IL scan), so ccxt signs Bitvavo requests with local time and never fetches the server time.
Done: the option is kept (harmless, and useful on OKX). Clock-skew safety on Bitvavo relies on Task 17's `MaxClockSkewMs` (5 000 ms, inside Bitvavo's 10 000 ms access window) through `GetServerTimeMsAsync` (`FetchTime`). This is documented on `CcxtExchangeAdapter.ClientConfig`.

## Task 16 — paper adapter: a capability fetch failure is Rejected
Plan: a paper stop-limit is placed only when the real exchange's `StopLimit` capability is true; the failure of that read is not specified.
Reality: `publicData.GetCapabilitiesAsync` can throw `ExchangeException` (markets not loadable); place methods never throw for exchange errors.
Done: `PaperExchangeAdapter.PlaceStopLimitOrderAsync` turns that exception into `Rejected "capacità di {id} non disponibili: {message}"`. No paper order is created, so a later retry is safe. A known id still returns its current ack first.

## Task 16 — exchange-id filter on Bitvavo fills and our-id resolution
Plan: Bitvavo fills query each distinct symbol of `orders.GetOpen(false)` + `GetClosed(false, 200)`; our id comes from `orders.GetByExchangeOrderId(id)` or a client-id match among the same rows.
Reality: those rows include orders sent to a previously connected exchange (the user can switch exchange). Their symbols would cost extra `FetchMyTrades` calls, and an exchange order id is unique only within one exchange.
Done: only non-paper rows whose `ExchangeId` equals the adapter's are used: the symbol list, the client-id match, `GetByExchangeOrderId` and the order lookups for cancel and trigger detection. Test `Fills_BitvavoAsksEveryKnownSymbol_ForeignTradesAreExt` (Bitvavo per-symbol calls, `ext-` for foreign trades).

## Task 17 — daily-loss test comment (ruling P01)
Plan: `DailyLoss_HaltsPersists_StopExitStillPlaced_EntryRefused` commented `// 10 660 ≤ 11 000 × 0,97`.
Reality: since Task 6 the daily loss is measured on the bot budget (spec 17.1).
Done: the comment reads `// 10 660 ≤ 11 000 − 10 000 × 0,03 = 10 700`. Assertions and values unchanged.

## Task 17 — client order ids are never reused, and never shared between accounts (rulings P07, P33)
Plan: TryPlace used the first k in `base..base+4` whose id was absent or stored Cancelled/Rejected, with `base = TakeProfitStepsDone` and kv `skip:{id}`.
Reality: FakeExchange and PaperExchange answer a known id with its current ack and create nothing, so a reused Cancelled/Rejected id would place nothing and overwrite the old row. The paper adapter reports the public exchange id, so paper and live hash to the same id on the day of a mode switch.
Done: an open order with the same symbol and purpose → return. Then `k = base..base+4` with `base = TakeProfitStepsDone × 5` for TakeProfit, else 0: no row → use it unless kv `skip:{acct}:{id}` is set (then return); a row of the other account, Cancelled or Rejected → next k; any other state (Pending incl. "esito incerto", Open, PartiallyFilled, Filled) → return; five used → return silently. The minimum-size skip writes `skip:{acct}:{id}`. Emergency stops take the smallest k with no row in any state or account. Test `CancelledOrOtherAccountIds_AreNeverReused`.

## Task 17 — the Reconciler never cancels an order it could not verify (ruling P26)
Plan: a transient `FindOrderAsync` error left the order untouched; anything else was not specified.
Reality: `FindOrderAsync` may throw a non-transient `ExchangeException` when closed orders could not be checked (Task 16), and the paper adapter answers Rejected "saldo insufficiente al momento dell'esecuzione" for a fill-time rejection (P74).
Done: any `ExchangeException` leaves the order untouched (caught per order); a non-transient one also journals one `alert` per id (kv `alert.find:{id}`). Only `null` marks the order Cancelled with the brief's `order` text. The paper fill-time rejection is journaled as a `decision` with that message and the order takes the exchange's state (Rejected), never Cancelled. Tests `Reconciler_UnverifiableOrder_KeptUntouched_OneAlert`, `Reconciler_PaperFillTimeRejection_IsADecisionNotACancel`.

## Task 17 — limit orders never carry a StopPrice (ruling P27)
Plan: TryPlace passed the signal's StopPrice on the order request.
Reality: a StopPrice on a limit order is meaningless and could be read as a stop by an adapter.
Done: every `PlaceLimitOrderAsync` request is `new OrderRequest(id, symbol, side, qty, price, purpose, reason)` with `StopPrice = null`; `Signal.StopPrice` only feeds `order.meta:{id}` `stopDistance`. Only the emergency stop request (stop-limit) has a StopPrice.

## Task 17 — ApplyFill computes cost before persisting, tax by difference (ruling P28)
Plan: the fill and the realization were stored first, then the ledgers were rebuilt and `LedgerFor(isPaper).Record(r).TaxEur` gave the tax.
Reality: the rebuilt cost ledger already contained the sell (cost understated, false "costo non documentato" alert), the tax ledger counted it twice, and `Record` throws on a late fill dated before the newest realization.
Done: public `ApplyFill(Fill)` uses `state.IsPaper`; a private `ApplyFill(fill, isPaper)` skips `ext-` fills, unknown orders, other-account orders and stored fills; for a sell it rebuilds the cost ledger from the stored fills (paper from `paper.reset_at`, live after the assigned holdings), sells `min(qty, ledger.Quantity)` once, builds the realization and reads `TaxForYear(y)` before any write; then `Fills.Add` (false → nothing else written), `AddRealization`, `taxEur = TaxForYear(y) after − before`, and one "costo non documentato = zero" alert when the quantity was not fully covered. `Record` is never called. Test `SellFill_CostFromStoredBuys_TaxCountedOnce` (8,25 € then 41,25 € for 2026, one alert).

## Task 17 — buys capped at MaxOrderEur, non-protective sells too (rulings P29, C01)
Plan: buy quantity `BuyAmountEur / price`; sell quantity `min(pos × SellFraction, pos − open non-emergency sells)`.
Reality: spec 17.1 makes 500 € a per-order cap; without it the risk manager refuses large trend entries and large take-profit/rebalance sells on every cycle.
Done: buys `RoundAmount(min(BuyAmountEur, MaxOrderEur) / price)`; sells other than StopExit and EmergencyStop `RoundAmount(min(<sell qty>, MaxOrderEur / price))` (floored, so no overshoot). When the sell cap bites, the order reason (and so the `order` journal line) ends with "(ridotto al massimo per ordine (500 €))", using the configured value. TakeProfitStepsDone still advances on the capped fill (P35). A sell whose remaining quantity is ≤ 0 (everything already in open sells) returns before an id is used.

## Task 17 — short history never aborts the cycle when giving a stop (ruling P30)
Plan: an assigned "trend" holding with `InitialStopDistance == 0` got `ExitRules.InitialStopDistance(Atr(completed)[^1], AtrStopMultiplier)`.
Reality: with fewer candles than the ATR period the value is NaN (or the series is empty) and `InitialStopDistance` throws.
Done: only a finite ATR > 0 sets the stop; otherwise the stop stays 0 (no stop, no emergency stop) and one `decision` "dati insufficienti per lo stop di {symbol}" is journaled per symbol per Rome day (kv `stopdata:{acct}:{symbol}:{yyyy-MM-dd}`). The ATR uses the configured `TrendAtrParams.AtrPeriod` (default 14, the brief's `Atr(completed)`), so it matches the strategy's own entry stop. Test `AssignedTrendHolding_GetsAtrStop_ShortHistoryKeepsZeroOnceADay`.

## Task 17 — daily candles refreshed on the UTC date (ruling P31)
Plan: daily candles fetched at most once per symbol per Rome day.
Reality: crypto daily candles close at 00:00 UTC, while the Rome day starts at 23:00/22:00 UTC.
Done: the in-memory cache (keyed by exchange and symbol) refetches `GetDailyCandlesAsync(symbol, now − 400 d)` when absent or when the cached fetch's UTC date is before today's UTC date, and upserts every fetch into `Candles` with the exchange id as source. A failed refresh keeps the cached set and retries next cycle. Only completed candles with positive prices reach the strategies.
Correction (final review F4): the last sentence was wrong for a kept set, whose newest candle was still in progress when it was fetched. See `Final review — daily candle cache`.

## Task 17 — the emergency stop is refreshed every live cycle (ruling P32)
Plan: the emergency stop was refreshed only after a TryPlace.
Reality: spec 17.4 wants a stop-limit on every live position at all times.
Done: in live mode while Running, the routine runs after each fresh, valid symbol is handled. An open EmergencyStop row (Pending included) is the existing stop; a Pending one is left for the Reconciler. The new id is picked (smallest free k) before the old stop is cancelled, and nothing is placed unless the exchange confirms the cancel. The keep rule is unchanged. A Rejected stop is retried with the next k only when quantity or stop changed or after 15 minutes (kv `es.retry:{acct}:{symbol}`), and its `decision` is journaled once per (symbol, error, Rome day) (kv `alert.es:{acct}:{symbol}:{yyyy-MM-dd}`). Test `EmergencyStop_KeptWhileStopMovesLessThan1Pct_ReplacedAfter`.

## Task 17 — shared review-alert helper (ruling P34)
Plan: the −20 %/−35 % review rule and text lived inside CryptoBot.
Reality: Task 19 needs the same rule and text for stocks.
Done: `public static class ReviewAlerts` (`Bot/ReviewAlerts.cs`) with `NextLevel(drop, stored)` and `Message(symbol, level, lastText, at)`; CryptoBot stores the returned level in kv `crypto.review:{acct}:{symbol}`. Texts unchanged.

## Task 17 — FilledQuantity and take-profit steps come only from fills (ruling P35)
Plan: SyncAsync copied the exchange's state and filled quantity; a TakeProfit order reaching Filled incremented TakeProfitStepsDone.
Reality: copying the exchange's filled quantity and then adding each fill counts it twice.
Done: the Reconciler copies only the exchange's State (plus a missing exchange order id and the error); placement stores the ack's state with FilledQuantity 0. `ApplyFill` sets `after = before + qty`, state `after ≥ qty ? Filled : (Cancelled stays Cancelled, else PartiallyFilled)`, and increments TakeProfitStepsDone when `before < Request.Quantity ≤ after`.

## Task 17 — config-derived objects rebuilt every cycle (ruling P36)
Plan: the constructor built the risk manager, trend parameters and default strategy factory.
Reality: settings changed in the UI must apply at the next cycle without a restart.
Done: the constructor stores only the injected `strategyFor`; each cycle reads `config()` once and builds `RiskManager`, `TrendAtrParams` and the default `StrategyFactory` delegate. The price window, daily-candle cache and capabilities cache stay on the instance. `StopAsync`, `RemoveEmergencyStopsAsync`, `Unhalt` and `GetEquity` read `config()` at call time.

## Task 17 — paper ledgers start at paper.reset_at (ruling P37)
Plan: paper cost and tax ledgers replayed every paper fill and realization.
Reality: a SIMULAZIONE reset must start a clean portfolio, as equity does.
Done: the paper cost ledger replays `Fills.Since(paper.reset_at)`; `LedgerFor(true)` replays realizations dated on or after the Rome date of `paper.reset_at`. Live ledgers unchanged.

## Task 17 — an invalid quote sends nothing (rulings P73, C04)
Plan: only stale or missing quotes skipped a symbol.
Reality: TrendAtr divides by price and ExitRules reads Last = 0 as a stop hit; a sell limit computed from bid 0 would be a market sell, and the minimum check would mark the exit's id as skipped for good.
Done: at the top of step 5 a quote with Bid ≤ 0, Ask ≤ 0, Ask < Bid or Last ≤ 0 skips the symbol: no strategy, ExitRules, order, emergency-stop refresh or skip marker. One `decision` (P73) and one `alert` (C04) per (symbol, episode), deduped with kv `alert.badquote:{acct}:{symbol}` and re-armed by the next valid quote. An emergency stop already on the exchange stays. Invalid quotes also never enter the anomaly window and never value positions for the halt check (the check waits for valid prices). Test `InvalidQuote_NoProtectiveSell_KeepsEmergencyStop`.

## Task 17 — fill sync pages through fills (carry-over 4)
Plan: one `GetFillsSinceAsync(null, since)` call per sync.
Reality: `CcxtExchangeAdapter` does not paginate `FetchMyTrades`, so a long downtime could return only the first page.
Done: SyncAsync repeats with `since = last fill time + 1 ms` while a page contains fills not stored yet, up to 20 pages per sync (the next sync continues from the newest stored fill). FakeExchange gained an optional `FillsPageSize` (default unlimited, existing behaviour unchanged). Test `Sync_PagesThroughFills`.

## Task 17 — OKX algo-stop fills matched through info.algoClOrdId (carry-over 6)
Plan: a fill whose order id is unknown is `ext-<order id>`.
Reality: when an OKX trigger stop fires, the child order gets a new ordId, so the stop's fills would surface as `ext-…`.
Done: `CcxtMapping.ClientIdOf(Cx.Trade)` reads `info.algoClOrdId`, and `GetFillsSinceAsync` passes it as the client id to the existing our-id resolution; without it the fill stays `ext-…`. Whether OKX trades carry that field still needs the live check recorded for REALE on OKX. Bitvavo is unaffected. Test `Trade_ClientIdFromAlgoClOrdId`.

## Task 17 — cases the brief leaves open
Plan: no rule for a failed server-time call, unconfirmed cancels, unexpected placement exceptions, buys other than Entry/Pac, a failed book read, or the BotState member kind.
Reality: each needs a safe default.
Done: (1) a failed `GetServerTimeMsAsync` keeps the last measured skew; before the first read the skew is unknown (see "unknown clock skew (fix round 1 ruling)"). (2) A row becomes Cancelled only when the exchange confirms the cancel; `StopAsync` counts only confirmed ones, and while the bot is stopped each cycle retries cancelling open Entry/TakeProfit/Rebalance/Pac rows (e.g. an "esito incerto" order the Reconciler later finds open), journaling each late confirmation (fix round 1, A5). A sell is not sent unless the symbol's emergency stop cancel is confirmed (it is postponed, fix round 1, A4). (3) An `ArgumentException` from a place call (price guard) is stored Rejected; any other exception is stored Pending "esito incerto: …" for the Reconciler. (4) Every buy writes `order.meta:{id}` (Rebalance too); a buy without meta opens a position owned by "pac", "rebalance" or "manual" by purpose. (5) `BotState` members are auto-properties rather than fields (same use, JSON-serializable). (6) A depth read failure on a non-protective order postpones it like the other technical failures (fix round 1, A4): "profondità del book non disponibile", journaled once per symbol and day.

## Task 17 — STOP never leaves a live position without its emergency stop (fix round 1, A1)
Plan: the emergency-stop routine ran only while Running and re-checked Running between cancelling the old stop and placing the new one.
Reality: `StopAsync` clears Running at once, outside the cycle gate, so a STOP landing during a replacement left the position with no stop at all.
Done: the routine runs on every live cycle that passed the Running gate, and the replacement is placed even if STOP arrived meanwhile (replacing is part of keeping it). The next cycle still returns early, so nothing new is placed after STOP. Test `StopDuringStopReplacement_PositionKeepsAnEmergencyStop`.

## Task 17 — protective rows never use up MaxOrdersPerDay; rejected stops retried on a real change only (fix round 1 ruling, A2)
Plan: `RiskContext.OrdersToday` counted every order created since Rome midnight; a rejected emergency stop was retried as soon as quantity or stop differed at all.
Reality: emergency-stop churn (one row per replacement) could starve take-profits and entries; a 0,01 move retried a persistently rejected stop.
Done: `OrderRepository.CountCreatedSince(since, isPaper, nonProtectiveOnly = false)` gains an optional filter; TryPlace passes `nonProtectiveOnly: true`, so StopExit and EmergencyStop rows do not count. A rejected stop is retried only when the keep rule would replace it (quantity changed, or stop ≥ 1 % above the last attempt) or after 15 minutes. Tests `TakeProfit_NotStarvedByEmergencyStopRows`, `RejectedEmergencyStop_RetriedAtMostEvery15Minutes`.

## Task 17 — the emergency stop obeys clock skew, stale data and invalid quotes (fix round 1, A3 + A6c)
Plan: the emergency stop was placed without `RiskManager.Check`.
Reality: the contract lets protective orders skip every limit except stale data, clock skew and (C04) an invalid quote.
Done: the replacement request is built (id picked first) and checked with the symbol's quote and skew before the old stop is cancelled; a refusal keeps the existing stop and journals one `decision` per (symbol, reason category, Rome day). Risk refusals for clock skew or stale data dedupe by category (no measured numbers in the key) and postpone the order like stale data; a measured skew above `MaxClockSkewMs` raises one `alert` per episode (kv `alert.skew:{acct}`). Test `ClockSkew_KeepsTheEmergencyStop_JournalsOnce`.

## Task 17 — unknown clock skew (fix round 1 ruling, A3)
Plan: a failed server-time read kept the last skew, 0 before the first measurement.
Reality: in REALE an unverified clock must not be assumed correct.
Done: until the first successful server-time read in live mode the skew is unknown: non-protective orders are refused with one "orologio non verificato" `decision` per symbol and day and postponed (the daily signal is not used up); protective orders, emergency stops included, go through with skew 0 because the exchange itself rejects bad timestamps. Paper mode keeps 0. Test `UnknownSkew_RefusesEntry_StillPlacesEmergencyStop`.

## Task 17 — technical failures postpone the signal (fix round 1 ruling, A4)
Plan: a missing market-rules read or an unconfirmed emergency-stop cancel before a sell returned silently, and the eval marker was written anyway.
Reality: that used up a one-shot daily signal (for example the P03 half sale) for the whole day.
Done: these cases, plus a failed book-depth read and the clock refusals above, journal one `decision` per (symbol, reason, Rome day) and return "postponed": when the postponed signal is the daily one, the eval marker is not written and the decision runs again next cycle. The daily decision itself is journaled once per candle (kv `eval.logged:{acct}:{symbol}`). Test `MarketRulesFailure_PostponesTheSignal`.

## Task 17 — STOP journals late cancels (fix round 1, A5)
Plan: the stopped-cycle sweep cancelled leftover orders silently; the STOP message did not mention unconfirmed cancels.
Reality: spec 9.7 journals every order action.
Done: each cancel the sweep confirms journals `stop` "STOP: annullato l'ordine {id} ({purpose}) confermato in ritardo"; the STOP message ends with "; annullamenti non confermati: {n}, ritentati a ogni ciclo" when some were not confirmed. Test `StopSweep_JournalsTheLateConfirmedCancel`.

## Task 17 — safety minors (fix round 1 ruling, A6)
Plan: (a) the cycle continued after a sync even if the mode had changed; (b) a below-minimum emergency stop was cancelled silently; (c) skew refusals deduped on a text containing the measured milliseconds; (d) every fresh price raised HighestPriceSinceEntry; (e) the invalid-quote alert mentioned emergency stops in SIMULAZIONE too.
Reality: each could run unreconciled, hide a missing protection, flood the journal, drag stops up on a bad tick, or mislead in paper mode.
Done: (a) after the sync the cycle returns when `Reconciled` is false; (b) one `decision` "Stop di emergenza non piazzabile: quantità sotto il minimo dell'exchange" per symbol and day (only when some quantity is left to protect); (c) category dedupe plus one skew alert per episode (above); (d) no ratchet while an anomaly pause is active (test `AnomalyPause_DoesNotRatchetTheHighestPrice`); (e) the paper alert reads "Quotazione non valida per {symbol} (…): nessun ordine finché non torna valida".

## Task 17 — fills of orders already terminal when placed (fix round 1 ruling, B1)
Plan: `since = (Fills.LatestTime ?? oldest open CreatedAt ?? now) − 1 min`.
Reality: on the first live trade a marketable limit that fills instantly is stored Filled with FilledQuantity 0 and its fill is older than `since`, so it was never imported.
Done: `since` is also floored at `CreatedAt − 1 min` of the account's recent closed orders (last 50 rows, created in the last 7 days) that are Filled, PartiallyFilled or Cancelled with FilledQuantity < quantity. Because `since` may now start before the newest stored fill, a page of already-stored fills ends the paging only once it reaches that newest fill. Step 2 journals one `alert` per order (kv `alert.fillgap:{id}`) when the exchange reports more executed quantity than the fills applied. Test `InstantFillOfATerminalOrder_IsImported`.

## Task 17 — buy fee charged in the base asset (fix round 1 ruling, B2)
Plan: a buy credited the gross fill quantity to the position.
Reality: exchanges such as OKX charge the buy fee in the coin bought, so the account holds quantity − fee.
Done: such a buy credits `quantity − fee` to the position and to the cost ledger (cost = received × price, plus the fee only where fees are deductible, never for crypto); `FeeEur` is unchanged (fee × price). Cash no longer subtracts that fee again, since it was paid in coins (equity would otherwise count it twice). Sells are unchanged. Test `BuyFeeInBaseAsset_CreditsTheNetQuantity`.

## Task 17 — golden-vector test for client order ids (fix round 1 ruling, B3)
Plan: ids were only checked for shape and distinctness.
Reality: a silent change of the derivation would break restart dedupe against stored ids.
Done: test `ClientOrderIds_GoldenVectors` pins two exact UUIDs, computed outside the code with PowerShell's SHA-256. No behaviour change.

## Task 18 — LimitsHash hashes normalized decimals (ruling P38)
Plan: `LimitsHash` = SHA-256 of the plain `JsonSerializer` bytes of the limits.
Reality: System.Text.Json keeps the decimal scale (`0.10m` -> "0.10") while the UI sends JS numbers (`0.1`), so an unchanged save of the risk form would change the hash and silently restart the 7-day SIMULAZIONE clock (spec 17.7).
Done: the hash serializes with a private `JsonConverter<decimal>` writing `ToString("G29", InvariantCulture)` (0.10 -> "0.1", 500.00 -> "500"; Read throws NotSupportedException). `ParamsHash` unchanged. Test `Eligible_AfterSevenDays_ChangedLimitsRestartTheClock` gained the scale-equality assertions (still 10 tests). Also: `Activate` sets `Mode=Live` and `Running=false` in one `BotState.Save`.

## Task 18 — 7-day SIMULAZIONE clock restarts after a gap over 24 h (controller ruling)
Plan: `paper7d` = `last_seen − since`; `RecordPaperActivity` only restarted the clock on a changed fingerprint, so two cycles 7 days apart passed even if the bot was off in between.
Reality: that contradicts spec 17.7 ("almeno 7 giorni di SIMULAZIONE").
Done: `RecordPaperActivity` restarts `since` when `now − last_seen > 24 h` (tolerance for reboots/short crashes) and journals an `alert` once ("SIMULAZIONE interrotta per più di 24 ore: il conteggio dei 7 giorni riparte"). The pinned test `Setup` and `Eligible_AfterSevenDays_...` now record activity daily (helper `Elapse`) instead of one 7-day jump. Also: `since` is written before the fingerprint; the `paper7d` detail floors to one decimal in it-IT ("6,9 giorni su 7"); `BotState.Save` writes `bot.running` before `bot.mode`; `LiveGate.Switch` sets `Running=false` before `Mode`, restores memory and rethrows on a failed save, journals only after success; `Activate` when already Live returns success without changes.

## Task 19 — duplicate suggestions found with GetByKey (ruling P21)
Plan: `Add`'s unique key blocks a second suggestion for the same symbol, side and day.
Reality: `Add` returns the existing id, so the journal entry and `SuggestionCreated` would fire again every cycle.
Done: `RunAsync` looks the key `{symbol}|{side}|{Rome date}` up with `Suggestions.GetByKey` before the limit, quantity, risk, fee and tax steps and before any journal entry.

## Task 19 — a missing ECB rate degrades (ruling P22)
Plan: the per-symbol fx call was not guarded.
Reality: `EurPerUnitAsync` throws `InvalidOperationException` when no rate exists within 7 days.
Done: `RunAsync` skips that symbol (no review alert, no suggestion) and journals one `alert` per currency and Rome day (kv `alert.fx:{currency}:{date}`). `MarkExecutedAsync` fetches fx after the id/argument checks and before `UpdateState`, rethrowing as `ArgumentException`. `AddHoldingAsync` retries with today's rate (only `AverageEntryPrice` needs it), then throws `ArgumentException` before any write.

## Task 19 — stock tax ledger replays in date order (ruling P28)
Plan: `StocksLedger()` replayed the stored realizations as returned.
Reality: `MarkExecutedAsync` accepts a caller-supplied `executedAt` that may precede stored realizations, and `TaxLedger.Record` needs date order.
Done: `StocksLedger()` replays with a stable `OrderBy(r => r.Date)`.

## Task 19 — buy suggestions capped at MaxOrderEur (ruling P29)
Plan: buy quantity `floor(BuyAmountEur / (limit × fx))`.
Reality: an amount above the 500 € cap would be refused by the risk check every cycle.
Done: `floor(Math.Min(BuyAmountEur, Risk.MaxOrderEur) / (limit × fx))`.

## Task 19 — non-protective sells capped at MaxOrderEur (ruling C01)
Plan: sell quantity `floor(qty × SellFraction)`.
Reality: spec 17.1 caps every single order at 500 €; the risk check would refuse the sell on every cycle.
Done: non-protective sells use `min(qty × SellFraction, floor(MaxOrderEur / (limit × fx)))`; when the cap bites the reason gets " — ridotto al massimo per ordine (500 €)". StopExit (protective) sells are not capped.

## Task 19 — short history never aborts the cycle when giving a stop (ruling P30)
Plan: a managed trend position with stop distance 0 gets 3 × ATR.
Reality: with too little history the ATR is NaN or missing.
Done: only a finite ATR above 0 sets `InitialStopDistance`; otherwise it stays 0 and one `decision` "dati insufficienti per lo stop di {symbol}" is journaled per symbol and Rome day (kv `once:stock:...`).

## Task 19 — shared review-alert helper (ruling P34)
Plan: own thresholds and text.
Reality: Task 17 provides `ReviewAlerts`.
Done: `ReviewAlerts.NextLevel` and `ReviewAlerts.Message` with the brief's drop formula and kv key `stock.review:{id}`.

## Task 19 — per-symbol stock tax category (ruling P39)
Plan: `inst.TaxCategory` (always Financial for stocks).
Reality: ETF/fund gains are capital income and government bonds are taxed at 12.5 %.
Done: `StockSettings.TaxCategories` (JSON `stocks.taxCategories`) and `TaxCategoryFor(symbol)`, used by the sell tax preview and by the realization in `MarkExecutedAsync`. Also `StockFeeRate` 0.0019 and `StockFeeMinEur` 2.95 as in the brief.

## Task 19 — monitored-only holdings get no suggestions (ruling P40)
Plan: monitored positions were passed as `null` and their Sell signals dropped.
Reality: spec 17.1 says imported or manual holdings are only monitored until "Gestita dal bot" is on, so a Buy for them would be wrong too.
Done: after the review alerts and the candle fetch the symbol is skipped when its position has `ManagedByBot == false`; no strategy runs.

## Task 19 — AddHoldingAsync takes an explicit source (ruling P41)
Plan: `Source` was derived (manual or csv) without a parameter.
Reality: the caller (Task 21) knows the origin.
Done: `AddHoldingAsync(symbol, quantity, unitCostEur, date, feesEur, managedByBot, string source, ct)`; `source` must be "manual" or "csv" (else `ArgumentException`, before any write); a merge keeps the existing row's `Source`.

## Task 19 — a stock position sold to zero is deleted (ruling P42)
Plan: the reduced quantity was upserted.
Reality: a zero-quantity row would linger and keep its review state.
Done: after the realization, a sale of the whole quantity deletes the row and kv `stock.review:{id}`; otherwise the reduced quantity is upserted.

## Task 19 — suggestionsEnabled, candle cache and CSV line endings (controller carry-overs)
Plan: `RunAsync(ct)`; candles per cycle; CSV split on `\r\n|\n`.
Reality: Task 22 needs to pause suggestions while keeping the review alerts; the Stooq fallback downloads a full CSV; git autocrlf changes fixture line endings and `ItalianNumber` does not trim CR/LF.
Done: `RunAsync(ct, bool suggestionsEnabled = true)` (false: review alerts and the candle refresh still run, no expiry and no suggestions); daily candles fetched at most once per Rome day per symbol (in memory, kv `stock.candles:{symbol}` after a restart, retry after 15 min when empty) and stored under source "stocks"; CSV lines split on CRLF, LF or CR and every field trimmed.

## Task 19 — the user's shares never become bot-managed (fix round 1, controller ruling, spec 17.1)
Plan: an `AddHoldingAsync` merge set `ManagedByBot = existing || argument`.
Reality: adding 1.200 CSV shares to 34 bot-managed ones made all 1.234 managed, so the bot sized sells on the user's own shares.
Done: a merge whose `managedByBot` differs from the row's flag throws `ArgumentException` (Italian message, both directions); Task 21 maps it to 422 or a per-row CSV error. Tests `AddHolding_MergeAcrossManagedFlag_Refused_BothDirections`.

## Task 19 — over-sell is an argument error (fix round 1, controller ruling)
Plan: `MarkExecutedAsync` threw `InvalidOperationException` for a sell above the position or with no position.
Reality: Task 21 maps that to 409 not_pending, but it is an argument error raised before any write.
Done: `ArgumentException` (422 invalid_request). Only the "not pending" case stays `InvalidOperationException`.

## Task 19 — per-symbol isolation, whole shares, PAC lookup, tax category, review reset (fix round 1, controller rulings)
Plan: one exception aborted the cycle; a full sell used the exact quantity; `LastPacBuy` scanned the newest 1.000 suggestions with an exact-case match; any `TaxCategories` value was used; a merge kept the old review state.
Reality: a bad symbol hid later review alerts; fractional shares cannot be sold at a broker; a lower-case watchlist entry repeated the PAC; Crypto/EmtEuro are invalid for stocks; the -20 %/-35 % levels referred to the old average.
Done: the per-symbol body is in try/catch (one `decision` "errore nel ciclo per {symbol}" per Rome day); sells are floored to whole shares and a holding under 1 share gives one decision "quantità frazionaria: vendi manualmente"; `SuggestionRepository.ListBySymbol` (case-insensitive) feeds `LastPacBuy`; only Financial, GovBond and Fund are accepted, anything else falls back to Financial with one decision per symbol and day; both merges (AddHolding, MarkExecuted buy) delete kv `stock.review:{id}`; CSV rows whose fields are all empty are blank lines.

## Task 20 — shared status lines, SMTP test seam, scrubbed failures (ruling P75)
Plan: `BotCommands.StatusTextAsync` built its own status lines; `EmailNotifier(Func<EmailSettings>, Func<string?>)`; exceptions passed through as thrown.
Reality: the daily summary (Task 22) needs the same three lines; SMTP cannot be contacted in tests; HttpClient/SMTP exception messages can carry the bot URL (token) or the password.
Done: `BotCommands.SummaryLines(state, equityEur, todayEur, pendingSuggestions)` is public static and `/stato` uses it (texts unchanged). `EmailNotifier` has an optional third constructor parameter (a send delegate, default `SmtpClient`). Telegram and email failures are rethrown as new exceptions without inner exception and with a scrubbed message (a timeout becomes a fixed Italian message; a caller's own cancellation is rethrown unchanged). Email sends are bounded by a 60 s timeout and the hub delivers to all channels at once, each bounded by 90 s (both injectable); a text is marked as sent only after at least one channel delivered it. The Telegram long poll needs an HttpClient with a timeout above 35 s (the named "market" client has 15 s): Task 21/22 wiring must give it its own client.

## Task 21 — strategy validated before any write, fetch or run (ruling P06)
Plan: settings PUTs and the backtest used the strategy as sent.
Reality: `StrategyFactory.Create` now throws `ArgumentException` (Italian message) for out-of-range parameters.
Done: `PUT /api/crypto/settings`, `PUT /api/stocks/settings` and `POST /api/sim/backtest` call it first (after the password check) and answer 422 `invalid_request` with its message; a missing strategy is 422 too.

## Task 21 — crypto watchlist is EUR-only (ruling P17)
Plan: `*/EUR` unless `AllowNonEurPairs`.
Reality: paper, risk, equity and tax assume EUR pairs.
Done: every symbol, trimmed and upper-cased, must match `^[A-Z0-9]{2,10}/EUR$`, else 422 "solo coppie in EUR", whatever the flag says; duplicates are dropped.

## Task 21 — a missing ECB rate degrades (ruling P22)
Plan: the fx call could throw out of the endpoints.
Reality: `EurPerUnitAsync` throws `InvalidOperationException` when no rate is within 7 days.
Done: `POST /api/stocks/portfolio` and `…/executed` map the `ArgumentException` from Task 19 to 422; `GET /api/stocks/portfolio` catches per row (value and P&L null); the HUD turns the stock totals null (P57).

## Task 21 — per-symbol stock tax category (ruling P39)
Plan: no tax category in the stock settings.
Reality: ETFs/funds and government bonds are taxed differently.
Done: `GET`/`PUT /api/stocks/settings` round-trip `taxCategories` (`financial`, `govBond`, `fund`); other values, crypto keys or unsupported symbols are 422; a fresh dictionary with upper-case keys is stored. Backtests and estimates build stock instruments with `TaxCategoryFor(symbol)`.

## Task 21 — holdings carry their source (ruling P41)
Plan: `AddHoldingAsync` without a source.
Reality: the contract signature has `string source`.
Done: `POST /api/stocks/portfolio` passes "manual", the CSV import passes "csv".

## Task 21 — crypto year-end deadline is Rome midnight (ruling P43)
Plan: "crypto 31/12 (ora UTC dell'exchange)".
Reality: the ledger dates crypto by Rome time.
Done: HUD alert `year-end` (info, from 1 December): "… crypto 31/12 entro le 23:00 UTC (mezzanotte a Roma)".

## Task 21 — expiring-loss alert names the realization year (ruling P44)
Plan: "minusvalenze {year} scadono il 31/12".
Reality: expiring entries were realized in year − 4.
Done: one warn alert `losses-expiring` "minusvalenze {year − 4} scadono il 31/12" (link `#/impostazioni`) when the live crypto or the stock ledger has losses expiring this Rome year.

## Task 21 — no phantom stop (ruling P45)
Plan: `stopPrice` from `ExitRules.StopPrice`, emergency stop from the open order or `ExitRules.EmergencyStopPrice`.
Reality: positions without a stop distance (assigned, PAC) would show a stop that does not exist.
Done: `hasStop = StrategyId == "trend" && InitialStopDistance > 0`; `stopPrice` and the computed emergency price only with `hasStop`; an open EmergencyStop order's `StopPrice` always wins.

## Task 21 — one DTO shape for REST and SSE (ruling P46)
Plan: SSE carried raw objects (DataPoint, journal entry with a JSON string).
Reality: the UI merges SSE items into REST lists.
Done: `ApiViews.BuildQuoteDto(symbol, dataPoint, withSpark)` (spark omitted on SSE); `AlertDto(Id, Level, Text, Link)` with fixed ids and `j{id}` for journal alerts; `JournalDto.Data` is a JSON object or null (the CSV keeps the raw string); `balancesPreview` is `[{asset, total}]`, EUR first, at most 5.

## Task 21 — autostart read through the COM Task Scheduler (ruling P47)
Plan: `schtasks /Query /FO LIST /V`.
Reality: localized output on an it-IT machine; `/XML` has no runtime state.
Done: `IAutostartProbe` (tests use a fake); `WindowsAutostartProbe` reads `Schedule.Service` read-only via `dynamic` inside `Task.Run(...).WaitAsync(5 s)` with `FinalReleaseComObject`; the pure `AutostartMapping` gives `notRegistered`/`disabled`/`ready`/`running`/`unknown` and `lastRunAt` (null before 2000 or for result 0x41303). The HKCU Run value is only read. Nothing creates, changes or deletes a task, Run value or shortcut.

## Task 21 — backtest results round-trip from Storico (ruling P48)
Plan: `BacktestResult` + `id`.
Reality: Storico loads had no in-sample fraction and no pinned shape.
Done: `BacktestDto` = result members + `Id` + `InSampleFraction`; `ResultJson` is that dto (id 0) serialized with the HTTP options; `GET /api/sim/backtests/{id}` sets `id` on the stored JSON through `JsonNode` (404 `not_found` when missing).

## Task 21 — SSE streams end on shutdown (ruling P49)
Plan: the stream loop ended only on `RequestAborted`.
Reality: open UIs held a graceful stop for the 15 s shutdown timeout.
Done: the loop uses `RequestAborted` linked with `ApplicationStopping`; cancellation returns normally and the client is removed in `finally`.

## Task 21 — assigned holdings change live positions by the delta (ruling P50)
Plan: each assigned holding saved as a new live `PositionState`.
Reality: the UI resends the full list on every save.
Done: per asset (case-insensitive) `delta = new − old`: 0 leaves the position alone; > 0 creates it or raises quantity and weighted average; < 0 lowers it and at 0 deletes it with kv `crypto.review:live:{symbol}`. Highest price, stop distance, steps and strategy are kept.

## Task 21 — mode live can answer 409 (ruling P51)
Plan: `Activate` alone decided the error.
Reality: `Activate` cannot produce `password_not_set`.
Done: confirm (400) → missing or empty hash (409) → `Activate` (422 `live_not_allowed` with `checks`, 401 `wrong_password`). Back to paper: `StopAsync("mode")` while still live, then `SwitchToPaper("ui")`; paper → paper is a no-op returning the status.

## Task 21 — Telegram has its own client and honours Enabled (ruling P52)
Plan: the notifier could use the shared "market" client.
Reality: its 15 s timeout cancels the 25 s long poll; `Enabled` had no effect.
Done: one `TelegramNotifier` (also the hub's notifier) with `new HttpClient { Timeout = 40 s }`; its chat id func (`ServiceSetup.TelegramChatId`) is null when Telegram is disabled. `POST /api/notify/test` answers "Non configurato" without calling `TestAsync` when Telegram is disabled or token/chat id is missing.

## Task 21 — SSE uses the HTTP JSON options (ruling P53)
Plan: unspecified serializer.
Reality: `ConfigStore.JsonOptions` is indented and the default options are PascalCase.
Done: `SseHub(JsonSerializerOptions, IHostApplicationLifetime)` gets the `IOptions<JsonOptions>` serializer (camelCase, string enums, not indented, NaN → null); one `data:` line per frame.

## Task 21 — exchange capabilities stored in kv (ruling P54)
Plan: no task wrote `crypto.capabilities`.
Reality: the UI capability rows and the stop-limit warning need them.
Done: a successful connection test stores them, `PUT /api/crypto/connection` deletes them, `GET /api/crypto/connection` returns them (null when absent), and the HUD adds `no-stop-limit` when stored caps have `StopLimit == false`.

## Task 21 — changing exchange resets SIMULAZIONE (ruling P55)
Plan: `PUT /api/crypto/connection` only stored keys.
Reality: DB rows are keyed only by `is_paper`.
Done: a different exchange id is refused (422) in REALE or with live open orders or positions; otherwise the bot is stopped (outside the lock), keys and id are saved, the shared `PaperReset.RunAsync(skipStop: true)` runs and the journal says "Exchange cambiato da {old} a {new}: SIMULAZIONE azzerata". `POST /api/sim/paper/reset` uses the same steps.

## Task 21 — missing Fear & Greed is null (ruling P56)
Plan: `DataPoint<int>` value 0 when missing.
Reality: the UI would show "Fear & Greed 0".
Done: `FearGreedDto` value and label are null while `AsOf` is null.

## Task 21 — HUD portfolio formulas (ruling P57)
Plan: totals not pinned.
Reality: crypto, stocks and P&L needed one definition; a missing stock value must show `—`.
Done: crypto from `GetEquity()`, stocks from the portfolio helper; `pnlTotalEur` subtracts the budget and, in REALE, the assigned holdings' cost; any held stock without an EUR value makes `stocksEur`, `totalEur` and `pnlTotalEur` null.

## Task 21 — config writes replace collections (ruling P58)
Plan: mutate `store.Current`.
Reality: the 24/7 loops read config collections without the lock.
Done: under `lock (store)` every endpoint assigns fresh lists/dictionaries/settings objects (watchlists, assigned holdings, opening losses, tax categories, Telegram/email settings), then `store.Save`, then journals `config` (never secret values).

## Task 21 — tax summary year range (ruling P72)
Plan: any year.
Reality: `TaxForYear(huge)` loops without end.
Done: `year` outside 2020..(current Rome year + 1) or not a number → 422 `invalid_request`; missing → current year.

## Task 21 — SSE Cache-Control is no-store
Plan: `Cache-Control: no-cache` on `/api/stream`.
Reality: Task 13's `SecurityMiddleware` sets `no-store` on every `/api` response in an `OnStarting` callback that runs after the handler's header (ruling P19).
Done: the handler sets `no-cache`, the client receives the stricter `no-store`; the middleware is unchanged.

## Task 21 — request bodies, error filter and shared builders
Plan: minimal-API body binding; endpoint files only.
Reality: binding failures answer an empty 400 and an unexpected exception an empty 500, against "every error carries an Italian message".
Done: handlers read JSON bodies themselves (malformed → 422 `invalid_request`; empty → no body, so a password route without a body answers 409/401). A group filter turns any escaped exception into 500 `{ error: "internal", message: "Errore interno" }` and logs it with the exception (the engine's logger scrubs secrets); known validation errors are mapped to 422 at their call sites (fix round 1, I4). Shared helpers live in `Api/EndpointsCommon.cs` (matches `Api/Endpoints*.cs`): `ApiHelpers` and the `ApiViews` singleton (status, quote, order, journal, alert, suggestion and stock-row builders; Task 22 uses `Status()` and `BuildQuoteDto`). `ExchangeProvider` has an internal constructor with public/live adapter factories for tests.

## Task 21 — details the brief left open
Plan: unspecified.
Reality: each needed a choice.
Done: the paper reset also deletes kv `bot.peak:paper` and today's `bot.daystart:paper:*` (an old peak would halt the new portfolio for drawdown at once); a failed connection test records `LastTestOk = false` with `LastTestAt`; the stock-symbol rule (.MI or a plain US ticker) also applies to manual holdings, CSV rows (per-row error), tax-category keys, backtest and estimate symbols; backtests and estimates use only completed candles with positive prices (crypto cached under the paper adapter's exchange id, which is the configured id in production); `PUT /api/settings/risk` rejects non-positive limits and fractions above 1 (422); HUD stale alerts cover only shown symbols the hub has data for; the journal CSV is newest first (its `Tipo`/`Mercato` use the UI labels since fix round 1, R17); `GET /api/journal` caps `limit` at 5000.

## Task 21 — API edits of live positions wait for the crypto cycle (fix round 1 ruling)
Plan: `PUT /api/crypto/settings` changed live positions under `lock (store)` only.
Reality: the cycle reads a position, awaits the candle fetch and writes it back (stop, highest price); the reconciler writes fills. An edit in between was lost, and a deleted position could come back.
Done: Task 17's `CryptoBot` gains `public Task<T> EditBetweenCyclesAsync<T>(Func<T> edit, CancellationToken ct)`, which runs `edit` under the existing cycle gate (the reconciler only runs inside a cycle). The settings PUT runs in it (gate first, then `lock (store)`; nothing awaits inside the lock), plans the P50 deltas from the old list, saves config.json first (restoring the in-memory values if the save fails) and only then writes the positions. A decrease or removal of an assigned holding with any open REALE order on that symbol is refused with 422 "Prima rimuovi gli stop di emergenza e attendi la chiusura degli ordini REALI su {symbol}"; increases stay allowed.

## Task 21 — the managed flag is set under the advisor gate (fix round 1 ruling)
Plan: `PATCH /api/stocks/portfolio/{id}` did Get then Upsert.
Reality: a running stock cycle, an execution or an added holding could write the old flag back.
Done: Task 19's `StockAdvisor` gains `public Task<StockPositionRecord?> SetManagedByBotAsync(long id, bool managed, CancellationToken ct)` (under its gate: re-read, upsert, journal `manual`; null = 404). The PATCH calls it.

## Task 21 — unexpected exceptions are 500 and logged (fix round 1 ruling)
Plan: the error filter mapped every escaped `ArgumentException` to an unlogged 422.
Reality: a programming error looked like a validation error and left no trace.
Done: the filter answers 500 `{ error: "internal", message: "Errore interno" }` and logs the exception (scrubbed by the engine's logger). Local 422 catches: `LiveGate.Evaluate`/`Activate` (live-eligibility, mode), the tax ledgers built from `OpeningLosses` (HUD, tax summary), plus the existing ones (strategy, backtester, holdings, executions, tax settings).

## Task 21 — exchange change and paper reset run between two cycles (fix round 1 ruling)
Plan: the P55 save and the paper reset ran while a cycle could be using the paper account.
Reality: a cycle could place or fill paper orders on the account being reset.
Done: after the outside-lock `StopAsync`, the key/exchange save and the synchronous reset steps (`PaperReset.Run`) run inside `CryptoBot.EditBetweenCyclesAsync`, for both `PUT /api/crypto/connection` and `POST /api/sim/paper/reset`; the live-state check is repeated inside it, and an exchange change publishes SSE `status`.

## Task 21 — connection test results only for the settings tested (fix round 1 ruling)
Plan: the test always recorded `LastTestOk` and the capabilities.
Reality: keys or exchange saved during a slow test would inherit its result.
Done: the exchange id and API key are captured at the start; if either changed by the end, nothing is recorded (no `LastTestOk`, no `crypto.capabilities`) and the answer is `ok: false`, "Le impostazioni dell'exchange sono cambiate durante il test: ripeti il test.".

## Task 21 — the live gate treats an empty hash as not set (fix round 1 ruling)
Plan: Task 18's `password` check tested `PasswordHash != null`.
Reality: carry-over 7 treats `""` as not set everywhere else.
Done: `LiveGate.Evaluate` uses `!string.IsNullOrEmpty(PasswordHash)`; nothing else in LiveGate changes.

## Task 21 — password for retargeting the SMTP password and for opening LAN (fix round 1 ruling)
Plan: `PUT /api/notify` needed the password only when a secret was sent; `PUT /api/settings/security` enabled LAN without it.
Reality: pointing a stored SMTP password at another server or user would send it there; LAN access widens who can reach the engine.
Done: `PUT /api/notify` needs the app password (`password`, also accepted as `currentPassword`) when the email host or user changes while an SMTP password is stored; `PUT /api/settings/security` needs `currentPassword` to turn LAN on once a password exists. Codes as for the protected routes: 401 `wrong_password`, 409 `password_not_set`. The UI (Tasks 25/26) must send it in those cases.

## Task 21 — passphrase, opening losses, balances (fix round 1 rulings)
Plan: an empty passphrase removed the stored one and was never required; an omitted `openingLosses` cleared the list; a balance failure answered an empty list.
Reality: OKX needs a passphrase; the UI sends `passphrase: null` when the field is left empty; a partial tax PUT erased the zainetto; the UI could not say why there were no balances.
Done: `PUT /api/crypto/connection`: null keeps the stored passphrase, "" clears it, and an exchange whose profile `RequiresPassphrase` (myokx) without one is 422. `PUT /api/settings/tax`: an omitted `openingLosses` keeps the stored list. `GET /api/crypto/balances` on a failure answers `{ asOf: null, items: [], message: "Exchange non raggiungibile: …" }` (scrubbed; `message` only then). `PUT /api/settings/risk` updates `hub.CryptoMaxAgeSeconds` inside the config lock.

## Task 21 — exchange provider: REALE needs keys, Reset keeps paper, adapters log (fix round 1 ruling)
Plan: `Reset()` dropped the keyed and the paper adapters; `For(Live)` built a keyless adapter without keys; the adapters had no logger.
Reality: a second paper adapter for the same id would share kv `paper.state.{id}` with the one a cycle still holds; a keyless REALE adapter fails later and less clearly.
Done: `Reset()` drops only the REALE adapter (paper is rebuilt only when the exchange id changes, one instance per id); `For(Live)` without stored keys throws `ExchangeException("Chiavi API non impostate")`; an optional `ILoggerFactory` (constructor) gives the ccxt adapters a logger (scrubbed by the engine's logger). STOP in REALE without keys still stops the bot and journals that open orders could not be cancelled; removing emergency stops then answers 422 with that message.

## Task 21 — the Telegram client is owned by the container (fix round 1 ruling)
Plan: the 40 s `HttpClient` was created inside the notifier factory and never disposed.
Reality: it outlived the host.
Done: it is a keyed singleton (`"telegram"`), disposed with the container.

## Task 21 — candle downloads memoized per day, failures logged (fix round 1 ruling)
Plan: an incomplete cache refetched on every backtest/estimate and swallowed errors silently.
Reality: Kraken's 720-candle limit refetched every time; a failing source left no trace and `no_data` gave no cause.
Done: kv `candles.fetched:{source}:{symbol}` = "{UTC date}|{from}" after a successful download; the same day, a start at or after that `from` is not downloaded again. A failed download is logged (scrubbed) and its cause is appended to `no_data` ("Download non riuscito: …").

## Task 21 — CSV import and backtest input limits (fix round 1 rulings)
Plan: the import buffered the whole body before checking 5 MB and only `ArgumentException` was a row error; the backtest accepted any `to`, any span and found duplicates only in the Backtester.
Reality: a large body was fully buffered; another row failure aborted the import without its journal line; a far-future or decades-long backtest wasted downloads.
Done: import: `Content-Length` over 5 MB is refused before reading, `IHttpMaxRequestBodySizeFeature` is lowered, and the body is read up to 5 MB + 1 byte (422 "File CSV troppo grande (massimo 5 MB)."); any per-row exception is that row's error (unexpected ones logged), rows run with `CancellationToken.None`, and the summary journal line is always written. Backtest: `to` after today (Rome), a span over 15 years and duplicate symbols are 422 before any fetch.

## Task 21 — request enums must be names; CSV labels; null doubles (fix round 1 rulings)
Plan: the HTTP options accepted integer enum values; the journal CSV used raw kinds; `null` read into a `double` became NaN.
Reality: `"regime": 7` stored an undefined enum; the export did not read like the Diario and a cell starting with `=` could run as an Excel formula; a missing number silently became NaN.
Done: the API's `JsonStringEnumConverter` has `allowIntegerValues: false` (plus `Enum.IsDefined` checks on request regimes and loss baskets): 422. CSV `Tipo`/`Mercato` use the UI's Italian labels and a cell starting with `=`, `+`, `-` or `@` gets a leading `'`. `NanAsNullDoubleConverter.Read` throws `JsonException` for anything but a number (`double?` still reads null).

## Task 21 — test hooks in the shared fakes (fix round 1)
Plan: `FakeExchange` (Task 16) and `ScriptedStockData` (Task 19) returned at once.
Reality: the I1/I3 race tests need a cycle paused inside its candle fetch.
Done: `FakeExchange.BeforeAsync` (awaited at the start of `GetDailyCandlesAsync` and `GetBalancesAsync` with the method name) and `ScriptedStockData.BeforeDaily`; both null by default, so existing tests are unchanged.

## Task 22 — the stocks loop pauses only suggestions on STOP (ruling P60)
Plan: the `stocks` loop ran `StockAdvisor.RunAsync` whenever Borsa Italiana or NYSE was in continuous trading, whatever STOP said.
Reality: spec 9.5: after STOP every surface says "fermo", so new stock suggestions must stop too; spec 4 forbids silent failures, so the −20 %/−35 % review alerts of monitored holdings must not.
Done: the loop calls `Stocks.RunAsync(ct, suggestionsEnabled: State.Running)`. While stopped there are no new suggestions and no expiries; review alerts and the candle cache keep running. Pinned by `StocksLoop_WhileStopped_ReviewAlertStillRaised_NoSuggestion`.

## Task 22 — stock quotes fetched once even outside the session (ruling P59)
Plan: `MarketRefresher` fetched a stock quote only while its venue was not `Closed`.
Reality: with a fresh data folder, or after an evening or weekend restart, ENI.MI showed `—` until the next open.
Done: a symbol without a hub value is fetched whatever the phase; a symbol with a value keeps the in-session-only rule. Both stay at most once per 60 s per symbol. Pinned by `MarketRefresher_MissingStockFetchedOutsideSession_PositionsFed_ErrorText`.

## Task 22 — the SSE quote payload is the HUD QuoteDto (ruling P46)
Plan: "`hub.QuoteChanged` → SSE `quote`" with the raw `DataPoint<Quote>`.
Reality: the UI reads `symbol` and `last` from the payload, which `DataPoint` does not have.
Done: `MapBotMercatiApi` wires `hub.QuoteChanged` once: `sse.Publish("quote", views.BuildQuoteDto(symbol, point, withSpark: false))`. The handler is skipped while no UI is connected and swallows (and logs) its own errors, because the hub rethrows a subscriber's exception to the caller and a crypto cycle must never fail over the UI. Task 21's `Stream_FramesUseHttpJson_PingsAndEndsOnShutdown` used to publish the quote by hand. It now relies on the wiring, and its `Single` quote frame also proves there is no double-wiring.

## Task 22 — the startup reconcile runs under the crypto cycle gate (carry-over 1)
Plan: `StartupAsync` called `Reconciler.ReconcileAsync` directly.
Reality: Kestrel serves the API while the runner starts, so an API edit (`EditBetweenCyclesAsync`) could interleave with the reconcile.
Done: new `CryptoBot.ReconcileAsync(CancellationToken)` runs the reconcile under the cycle gate, and `StartupAsync` calls it. On failure it journals the alert `"Riconciliazione non riuscita: {msg}. Nessun nuovo ordine finché non riesce."`; every cycle then reconciles before it places anything. Pinned by `Startup_ReconcilesInsideTheCycleGate`.

## Task 22 — MarketRefresher feeds positions and keeps the stock error (carry-over 4)
Plan: the contract constructor has no repository and no error source, so only watchlists were fed. `FallbackStockData` drops Yahoo's reason.
Reality: the advisor's review alerts and the HUD read `hub.GetQuote(symbol)` for every holding, so a monitored holding outside the watchlist got no quote and no alert. A failed stock fetch had no meaningful error.
Done: two optional trailing constructor parameters. With `Repositories? repo`, the refresher feeds the current account's crypto positions and every stock position, using the same spellings as the CryptoBot (Ordinal) and as the advisor and HUD (trimmed, first spelling wins). With `Func<string, string?>? stockError`, `ServiceSetup` passes `YahooStockData.LastError`, and the fallback text is `"quotazione non disponibile"`. The brief's eight-argument call is unchanged.

## Task 22 — details the brief left open
Plan: the brief left some details open, or stated them less precisely than the code needed.
Reality and Done:
- ECB: a failed refresh after 16:30 is retried hourly, not every 20 s.
- Fear & Greed: a failure records `"indice Fear & Greed non disponibile"` and is retried the next hour.
- Daily loop: the backup and the 21:00 summary run independently, so a failing backup never holds back the summary. The first failure is rethrown, which gives one alert per streak.
- The kv key `job.summary.last` is written before the summary is queued, so a summary is never sent twice.
- The backup's journal `config` entry names only the file (`Backup giornaliero del database: botmercati-yyyyMMdd.db`).
- Daily summary: invalid opening losses show `—` in the tax line (the HUD names the problem) instead of failing the summary every day.
- `BotRunner.StopAsync` marks the clean shutdown unless the runner itself crashed (`ExecuteTask.IsFaulted`), so a crash is never reported as regular.
- `ExecuteAsync` yields first, so the host and Kestrel start without waiting for the reconcile.
- The ECB refresh runs only when the registered `IFxRates` is `EcbFx`, so test overrides never reach the network.
- SelfTest: `Program` passes `options.Port`, so `--port` is honoured.
- SelfTest clock check: the exchange time is compared with the middle of the call, which removes the network latency bias.
- SelfTest exchange-time check: it has the same 10 s timeout as the sources.
- SelfTest requests carry the engine's User-Agent.
- SelfTest: a failed exchange-time check prints its reason in brackets.

## Task 22 — fix round 1 (controller rulings)
Plan: Task 22 as first committed.
Reality: the review found five problems.
- `--selftest` loaded config.json before the selftest. A corrupt file was renamed away and then reported as "[OK] Configurazione predefinita"; an IO error crashed the process.
- Alerts named loops in English.
- A timed-out shutdown was marked clean.
- The runner could start before Kestrel bound the port, so a busy port wrote a restart row on every scheduled retry.
- A failing market source backed off the whole quotes loop.
Done:
- **Selftest.** `Program` loads nothing. The new `SelfTest.RunForEngineAsync(options, http, serverTimeFor, clock, output, ct)` is shared by `Program` and the tests. It hands the exchange id that check 1 read (the default when that read failed) to the clock check. A corrupt file is warned by the check, and an IO error is `[ERRORE] Configurazione non leggibile` with exit 1.
- **Italian alert labels.** Loop names in alerts: quotes → quotazioni, stocks → azioni, daily → attività giornaliere, telegram → Telegram, notify → notifiche; crypto unchanged. The logs keep the ids. No pinned test used the English names. The notification hub now runs as a guarded `notify` loop, still hosted once.
- **Clean-shutdown mark.** `StopAsync` marks it only when this run claimed the flag (startup ran) and its task has completed without a fault.
- **Wait for the host.** `BotRunner` gains an optional constructor parameter, `IHostApplicationLifetime? lifetime` (the container injects it). It awaits `ApplicationStarted` (honouring the stopping token) before `StartupAsync`. A host that never starts writes nothing and reconciles nothing.
- **Market sources.** `MarketRefresher` gains a third optional parameter, `Journal? journal`. Each source journals `"Errore nell'aggiornamento {fonte}: {msg}"` once per failure streak; a source with nothing due neither ends nor extends a streak. `RefreshAsync` no longer rethrows, so the quotes loop keeps its 20 s cadence.
- **Startup resilience.** The end of `StartupAsync` is guarded: the restart and warning journal writes, the notification and `Publish("status")` each log their own failure. A failed startup reconcile marks the crypto loop as failing, so the first failing cycle of the same outage does not alert again.
- **Shared registration.** The new `ServiceSetup.AddBotRunner()` (hosted `BotRunner` plus a 15 s `ShutdownTimeout`) is called by both `Program` and the hosted-runner test.

## Task 23 — api.js `get` takes no body (ruling P63)
Plan: the brief's wrappers read as `get(path, body?, opts?)`.
Reality: `get(url, { timeoutMs })` would send the options as a GET body, fetch would throw and the UI would show `offline`.
Done: `get(path, opts?)`; `post/put/patch(path, body?, opts?)`. `request` never attaches a body for GET or HEAD. Quiet GETs use `get(path, { quiet: true })`.

## Task 23 — node:test runs with the TAP reporter (ruling P62)
Plan: `node --test @paths`.
Reality: the portable node (v26.13.1) prints `ℹ pass N` with its default reporter when piped, so `# pass 8` never appears.
Done: `run-ui-checks.ps1` runs `node --test --test-reporter=tap @paths`; pass or fail is decided by `$LASTEXITCODE` only.

## Task 23 — PowerShell script encoding (ruling P61)
Plan: no encoding rule.
Reality: Windows PowerShell 5.1 reads BOM-less scripts as cp1252.
Done: `tests/ui/run-ui-checks.ps1` is pure ASCII (messages already were). Task 28 pins it.

## Task 23 — stale-data banner follows the server's per-quote flags (ruling P64)
Plan: banner and `.stale` on `#last-update` from `isStale(lastDataAt, 120)`.
Reality: `lastDataAt` is the newest quote of any market, so a stocks-only user would see a permanent false banner.
Done: both follow the `stale` flags of the live-column quotes (`/api/hud` plus SSE `quote`). The banner shows when a quote with a non-null `asOf` is stale and names the oldest such `asOf`; `lastDataAt == null` shows `Dati di mercato non ancora disponibili.` It re-renders on status, connection, quote and HUD refresh. `isStale` stays in `format.js`.

## Task 23 — SSE quote merge (ruling P46)
Plan: SSE `quote` updates rows.
Reality: SSE quotes carry no `spark`.
Done: the live column merges an SSE quote into the existing row by `symbol` (last, change, asOf, stale) and never overwrites or clears `spark`.

## Task 23 — topbar order and narrow-width behaviour (fix round 1)
Plan: spec 13 and the brief put the mode pill first, then the market pills; the Mercato button shows below 1100 px.
Reality: the first version put the market pills before the mode pill. Below 1100 px the topbar has no room for three market pills next to the mode pill, `Dati`, the bot toggle, Log and Mercato.
Done: order is title, mode pill, market pills, `Dati`, buttons. Below 1100 px the market pills (`.markets`) are hidden; the live column, which has the same data, opens through `Mercato`.

## Task 24 — Pannello tiles use the server's stale flag only (ruling P64)
Plan: brief step 4 dims a tile when `q.stale` or `isStale(asOf, 120 s crypto / 1200 s stocks)`, re-checked every 15 s.
Reality: a closed venue would dim its tiles every evening and weekend.
Done: a tile is `.stale` iff `q.stale` (HUD, refetched every 30 s, and SSE `quote`); no local age rule and no 15 s timer.

## Task 24 — SSE quote keeps the sparkline (ruling P46)
Plan: SSE `quote` updates price, change and `asOf`.
Reality: SSE quotes carry no `spark`.
Done: a tile keeps the HUD `spark` history and an SSE quote replaces only the last point (`last`); it never clears the line. Alerts are deduplicated by their string `id`; journal alerts (`j{id}`) that arrived by SSE survive the 30 s HUD refetch.

## Task 24 — portfolio KPIs (ruling P57)
Plan: `P&L oggi` without a note; all values numeric.
Reality: `pnlTodayEur` covers crypto only; `stocksEur`, `totalEur` and `pnlTotalEur` can be null.
Done: `P&L oggi` has the sub-line `solo crypto`; null values (also inside `Crypto … · Azioni …`) render as `—`.

## Task 24 — `get` options (ruling P63)
Plan: brief step 5 passes a timeout in the call.
Reality: `get(path, opts)` takes options and never a body.
Done: Stime calls `get('/api/estimates?symbols=…', { timeoutMs: 60000, signal })`; quiet GETs use `{ quiet: true }`.

## Task 25 — ETF/fund and government-bond lists in Regole azioni (ruling P39)
Plan: brief step 5 has only the watchlist, strategy and `Regime fiscale` in Regole azioni.
Reality: the server stores a tax category per symbol (`taxCategories`); symbols in no list are Financial.
Done: two extra chip lists, `ETF e fondi (guadagni = redditi di capitale)` (`fund`) and `Titoli di Stato (12,5%)` (`govBond`), prefilled from `GET /api/stocks/settings` and sent in the same PUT as `taxCategories`. A symbol in both lists is refused client-side; a 422 shows the server message.

## Task 25 — connection test preview (ruling P46)
Plan: brief step 4 says `balancesPreview` is shown without a shape.
Reality: it is `[{ asset, total }]` (non-zero, EUR first, at most 5).
Done: one row per item, `{asset} {qty(total)}`.

## Task 25 — changing exchange resets SIMULAZIONE (ruling P55)
Plan: `Salvare le chiavi API?` has a fixed text.
Reality: a different exchange resets the paper account and the 7-day count; the server refuses with 422 in REALE or with live orders/positions.
Done: when the selected exchange differs from the loaded `connection.exchangeId` the modal text gets the sentence `Cambiare exchange azzera la SIMULAZIONE (saldo, ordini e posizioni simulate) e il conteggio dei 7 giorni riparte.` appended; a 422 message is shown as a toast.

## Task 25 — GET options (ruling P63)
Plan: n/a.
Reality: `get(path, opts)` never takes a body.
Done: every view GET passes `{ quiet: true, signal }` as the second argument.

## Task 25 — server default trend object (ruling P65)
Plan: `strategyToFields` only maps `trend: null` to the defaults.
Reality: Task 12 stores `new TrendAtrParams()`: an explicit object with `takeProfitR: null` and a 28-digit `takeProfitFraction`.
Done: fields start from `TREND_DEFAULTS` overlaid with the non-null members of `cfg.trend`; the fraction maps to the select option within 1e-9. "Untouched" is decided on the parsed values (equal to the defaults), not on the strings, so `0,10` or `2;3` also keep `trend: null`. The pinned test lines were added to the first test.

## Task 25 — rebalance bands and 422 field names (ruling P77)
Plan: bands defaulted to 5 and 25 with no validation; 422 messages shown as sent.
Reality: the server messages carry C# property names (`SmaLong`, `TargetWeights`, ...).
Done: `Banda assoluta (punti %)` is validated 0,01–50 and `Banda relativa (%)` 0,01–100, after the row/weight errors. `italianizeServerMessage` (strategy.js) replaces whole-word property names with the Italian labels, and the Crypto and Azioni save flows show the mapped message. The take-profit fraction select is labelled `Frazione venduta a ogni presa di profitto`.

## Task 25 — `secured()` gets a `quiet` option
Plan: `secured` always toasts the server error.
Reality: for the strategy routes the toast would show the raw C# property names before the mapped message (P77).
Done: `secured(method, path, body, { quiet: true })` skips its own toast and rethrows; the strategy save flows show the mapped message inline and as one toast. Other callers are unchanged.

## Task 25 — notification password prompt on retarget (R5, Task 21)
Plan: `secured` only when a secret field is non-null.
Reality: the server also requires the app password when a stored SMTP password is pointed at another host or user.
Done: `secured('PUT', '/api/notify', …)` is used when a secret is sent or when `email.passwordSet` and host or user (trimmed, case-insensitive) differ from the loaded values; wrong_password / password_not_set are handled by `secured`. The passphrase field sends `null` when untouched (the stored one is kept); the brief has no "rimuovi" for it, so none is offered.

## Task 25 — extra controls
Plan: only `Rimuovi token` for notifications.
Reality: the SMTP password has the same "" = remove rule.
Done: a `Rimuovi password` button next to the SMTP password, and fully blank rows are ignored in the holdings and rebalance tables.

## Task 25 — fix round 1: loadInto generation guard and secured() texts
Plan: `loadInto` and `secured` as in Task 23.
Reality: a slow older load could overwrite a newer one (tab switches, REALE card), and `secured()` skipped the confirmation text when no app password was set yet.
Done: `loadInto` keeps a per-target generation counter and drops results of older loads; `secured` passes `title`/`text` into the first-password modal and, with `quiet`, toasts neither the security GET nor the first-password PUT failure. `fieldsToStrategy(kind, fields, market?)` and `strategyEditor(cfg, { market })` validate rebalance targets per market.

## Task 26 — crypto year-end deadline (P43)
Plan: `crypto 31/12 (attenzione: l'exchange usa l'ora UTC).`
Reality: the ledger dates crypto by Rome time; Rome is UTC+1 on 31/12.
Done: the Riepilogo fiscale line reads `crypto 31/12 entro le 23:00 UTC (mezzanotte a Roma).`

## Task 26 — Diario `data` is an object or null (P46)
Plan: the row click shows the data.
Reality: `data` is a JSON object or null.
Done: `JSON.stringify(data, null, 2)` is set via `textContent`; a row with `data == null` has no `<pre>` and no toggle.

## Task 26 — autostart tokens in Italian (P47)
Plan: raw `taskState`.
Reality: the server sends `notRegistered|disabled|ready|running|unknown`.
Done: shown as `non registrata`, `disattivata`, `pronta`, `in esecuzione`, `sconosciuto` (any other token: `sconosciuto`); `lastRunAt` through `dateTime()`.

## Task 26 — Verifica marker from the result (P48)
Plan: the split fraction came from the form.
Reality: results carry `inSampleFraction`.
Done: `splitIndexOf(result)` = `floor(equity.length × inSampleFraction)` only with `outOfSample` and a fraction < 1; the same for the POST response and for a Storico load.

## Task 26 — GET takes options, never a body (P63)
Plan: `get(path, body, opts)`.
Reality: `get(path, opts)`; the backtest POST is `post(path, body, { timeoutMs: 180000 })`.
Done: all calls follow the real signatures (plus `quiet: true` so views show server messages inline).

## Task 26 — overfitting warning shows once (P66)
Plan: a fixed `Risultati passati non garantiscono…` line plus `warnings[]`.
Reality: the Backtester always adds `Ottimizzare sul passato non garantisce risultati futuri.`
Done: Risultati renders only `warnings[]` (each as `.banner-warn`); no fixed line.

## Task 26 — paper card has no running-since claim (P67)
Plan: `Bot {in funzione|fermo} dal {startedAt}`.
Reality: `StartedAt` is the engine start, not the bot start.
Done: `Bot {in funzione|fermo} · motore avviato il {dateTime(startedAt)}`.

## Task 26 — LAN switch needs the current password (Task 21 R5)
Plan: the brief PUTs `{ lanEnabled }` after the confirm modal.
Reality: with an app password set, turning LAN on needs `currentPassword` (401 `wrong_password` otherwise), but `secured()` always sends the field `password`.
Done: `secured(..., { passwordField })` (default `password`, unchanged for every other caller); the LAN switch calls `secured('PUT', '/api/settings/security', { lanEnabled: true }, { passwordField: 'currentPassword' })` after the VPN confirm modal. 401 and 409 show the server text, the switch is reverted on failure, and the answer "Riavvia il motore per applicare" is toasted. Turning LAN off sends a plain PUT.

## Task 26 — extra tested exports
Plan: only `RISK_DEFAULTS`, `riskToForm`, `formToRisk`, `lossesFromForm`, `journalQuery`.
Done: also `splitIndexOf` (simulazioni.js), `AUTOSTART_STATES` and `securityError` (impostazioni.js) so the P47/P48 behaviours and the security messages are unit tested. No behaviour change.

## UI polish — crypto candles while the bot is stopped (controller ruling)
Plan: the crypto daily-candle cache was filled only by the crypto cycle or a backtest (Pannello and the live column showed `—` and no sparks with the bot stopped, live check V1).
Reality: the HUD reads the cache whatever the bot state.
Done: `MarketRefresher` refreshes the crypto watchlist's daily candles once per UTC day per symbol through the current mode's exchange (source = exchange id, `now − 400 d`, as P31), retrying a failed symbol at most every 15 minutes. A fetch without a completed, sane candle counts as a failure ("nessuna candela giornaliera completa"). Failures raise the source's alert once per streak, naming the symbols (fix round 1). Only the watchlist is refreshed, as ruled (a held position outside the watchlist gets its candles from the bot's cycle).

## UI polish — `aboveSma200` with insufficient history (controller ruling)
Plan: `Estimate.AboveSma200` was `bool`, false with fewer than 200 candles, so Stime said "Sotto la media…".
Done: `bool?`, null when SMA200 is NaN (JSON null); the traffic light is unchanged (null counts as not above). Stime shows `Media a 200 giorni: dati insufficienti` without the slope. Core test: `Assert.Null(e.AboveSma200)`.

## UI polish — tax year from the server (controller ruling)
Plan: the Pannello KPI label used the browser's Rome year.
Done: `TaxYearDto.Year` (the engine's Rome year); the label is `Tasse stimate {taxYear.year}` (the browser year only if the field is missing).

## UI polish — real port and data folder (controller ruling)
Plan: Impostazioni → Informazioni and Backup hardcoded `127.0.0.1:8790` and `%LOCALAPPDATA%\BotMercati\data\backups` (live check V3).
Done: `/api/status` (and SSE `status`) carry the additive `port` (loopback listen port) and `dataFolder`; Informazioni shows `127.0.0.1:{port}` and `Cartella dei dati: {dataFolder}`, Backup shows `{dataFolder}\backups` (`—` until the status arrives).

## UI polish — Pannello recovery and dimming (controller ruling)
Plan: a failed first `/api/hud` load left the refetch painting detached nodes (Task 24 M1); tiles also dimmed on SSE loss through `data-live` (M2).
Done: the 30 s and `reconnect` refetch re-run the first load while the KPI row is not attached, and SSE `quote`/`alert`/`journal` handlers do nothing until it is. Tiles dim only on the server's `stale` flag; `data-live` moved from each KPI to the KPI row (`.grid-kpi`), the only Pannello part that dims on SSE loss.

## UI polish — stable alert order (controller ruling)
Plan: the Pannello alerts reshuffled on each refetch (Task 24 M9).
Reality: HUD alerts carry no time.
Done: `sortAlerts(list, seen, now)`: each alert is dated when the page first sees it (ties keep the order of first arrival); newest first. A refetch keeps known HUD alerts and SSE journal alerts in place; ids that disappear are forgotten.

## UI polish — opaque sticky banner and quiet estimates (controller ruling)
Done: the sticky Stime banner has `background-color: var(--bg-1)` with the indigo tint as a `background-image` (Task 24 M3). The estimates GET is `quiet`, so a failure shows once, in the error box (M6).

## UI polish — chart fixes (controller ruling)
Done: `lineChart` (re)appends its tooltip to `canvas.parentElement` whenever it is not connected there (Task 24 M7); the default `yFormat` is format.js `num` (M8). New tests: `linear` on a zero-span domain, `rangeLayout` with `low95 == high95 == last` (M10).

## UI polish — Simulazioni (controller ruling)
Plan: the backtest form checked only from < to; a 422 showed C# names; the strategy editor validated rebalance targets for no market; a late backtest or Storico load could overwrite a newer result; the paper card ignored SSE status (Task 26 M1–M3, M5).
Done: both date pickers have `max` = today (Rome); `backtestDateErrors` mirrors the server (`La data finale non può essere nel futuro.`, `Il periodo può essere al massimo di 15 anni.`, 29 February → 28 February as .NET `AddYears`). Backtest errors go through `italianizeServerMessage`. The editor gets `{ market: () => marketOf(symbols) }`. A generation counter guards `showResult` for both the backtest and Storico. The paper card keeps its reset form and reloads its info on `reconnect` and when SSE `status` changes the mode, the running flag or the engine start (the 20 s status beat alone does not reload it). The default start date uses the same `addYears(today, -3)`.

## UI polish — "Patrimonio simulato" (controller ruling)
Plan: the paper card showed `Patrimonio simulato {cryptoEur}` (0,00 € with the default budget 0 while the paper EUR balance was 10.000, live check V2).
Done: `Patrimonio del bot (budget): {hud.portfolio.cryptoEur}` and, in SIMULAZIONE, `Saldo virtuale dell'exchange simulato: {EUR total from /api/crypto/balances}` (`—` when the call fails or has no EUR row).

## UI polish — expired opening losses (controller ruling)
Plan: an expired stored opening loss failed the client validation, so nothing on the Fisco card could be saved (Task 26 M4).
Done: `splitExpiredLosses` puts stored losses with `yearRealized + 4 < current year` in read-only rows marked `scaduta (non più utilizzabile)`, outside the validation and the PUT, with the note `Le minusvalenze scadute (n) non vengono salvate: al prossimo salvataggio saranno rimosse.`

## UI polish — Diario (controller ruling)
Plan: "Carica altri" used `entries.length` (SSE rows counted, Task 26 M6); `data` showed as raw JSON in an expandable row (live check V4).
Done: "Carica altri" uses the count the server returned for the last page request (`hasMore`). `data` sits under the message in a closed `<details>` "Dettagli" as `chiave: valore` lines (nested values as JSON); the open state survives repaints. The clickable row and its detail row are gone.

## UI polish — del/dell'/dello before percentages (controller ruling)
Plan: "dello" before numbers pronounced with a vowel sound or z/s+consonant (0, 8, 11, 18, 80–89…).
Reality: Italian elides the article before a vowel: "dell'8%", "dell'11%", "dell'80%" ("dello 8%" is wrong), and 18 is "diciotto", so "del 18%". Only zero takes "dello"; no Italian number word starts with s+consonant.
Done: `ItalianNumber.WithDel` (Core) gives `dello 0,3%`, `dell'1,0%`, `dell'8,2%`, `dell'11,4%`, `dell'80,1%`, `dell'800,0%`, `del 18,0%`, `del 100,0%`, `del 1000,0%`; MarketEstimator uses it for "Negli ultimi 6 mesi il prezzo è salito/sceso …" and "Volatilità annua …". No UI text builds "del X%".

## UI polish — small cleanups (controller ruling)
Done: one `btn` (ui.js) and one `toPercent`/`toFraction` pair (format.js) replace the copies in strategy.js, simulazioni.js and impostazioni.js; `marketOf` uses strategy.js `symbolTokens`, the tokenizer of `parseSymbols`. `loadInto` checks the generation right before and after `render` and removes what an outdated async render left in the target. Router Riprova re-imports the view as `./views/{name}.js?r={n}` (kept for later visits), so a failed module is not reused from the browser's module cache. New node tests cover the async render cases.

## UI polish — candle refresh: open streak, skip, symbol names (controller ruling, fix round 1)
Plan: a pass where a failing symbol waited out its 15 minutes while another symbol succeeded ended the alert streak, so a pair that kept failing alerted again (every UTC day, on watchlist edits, on restarts).
Done: a pass with no failed fetch returns "no work" while any current watchlist symbol is still in its 15-minute wait, so the streak neither ends nor extends. The alert names the failing symbols: `Errore nell'aggiornamento delle candele giornaliere crypto: BTC/EUR (timeout), ETH/EUR (nessuna candela giornaliera completa)`. A symbol is skipped (done for the day) when the cache already holds yesterday's final candle, which is when it holds both yesterday's and today's rows (one fetch made today stores both; a row for yesterday alone may be the one stored before midnight, still open). This avoids a second fetch after the running bot's daily fetch, a backtest or an engine restart. A failing symbol filled that way counts as recovered.

## UI polish — loadInto and view-written content (controller ruling, fix round 1)
Plan: an outdated run that failed before render (e.g. a timed-out fetch) removed every node the newest load did not own, including a Diario SSE repaint.
Done: only a run that entered render drops late output. Content a view writes into the target outside `loadInto` is never cleaned by it (the comment in ui.js says so; the one case it cannot tell apart is an outdated async render resolving at that moment).

## UI polish — Informazioni, paper card, Diario values (controller ruling, fix round 1)
Done: Informazioni reads `/api/settings/security` too. With LAN access on, it reads `Interfaccia raggiungibile dalla rete su http://<nome-del-PC>:{lanPort} e da questo PC su 127.0.0.1:{port} (l'accesso da rete vale dal prossimo riavvio del motore).` With it off, it reads `Interfaccia solo locale su 127.0.0.1:{port} finché non attivi l'accesso da rete.` Without the payload it reads `Interfaccia su 127.0.0.1:{port}.` It reloads after the LAN switch. After a failed paper-card load, the next SSE status or `reconnect` reloads it. The simulated EUR balance shows `0,00 €` when the balances call succeeded without an EUR row, and `—` only when the call failed or the exchange could not be read (`message`). In the Diario "Dettagli", numbers are formatted it-IT (`qty`), booleans read `sì`/`no` and null reads `—`.

## UI polish — il/l'/lo in the crypto-share alert (controller ruling, fix round 1)
Plan: `Le crypto valgono …, il {pct} del patrimonio dichiarato: oltre il {pct} (solo un avviso)`.
Done: `ItalianNumber.WithIl` (same rule as `WithDel`): `l'11,0%`, `l'8,0%`, `lo 0,5%`, `il 18,0%`, `il 20,0%`. The alert reads e.g. `…, l'11,0% del patrimonio dichiarato: oltre l'8,0% (solo un avviso)`.

## Task 27 — desktop logs pruned (ruling P18)
Plan: `DesktopLog.Write` only appended to `desktop-yyyyMMdd.log`, so desktop logs grew without limit.
Reality: spec l.106 requires rotation; the engine prunes only `engine-*.log` (Task 12).
Done: after appending, the first write to a given UTC day's file in this process keeps the newest 10 `desktop-*.log` in `Logs` (ordinal name order, today's file included) and deletes the rest; `IOException`/`UnauthorizedAccessException` are swallowed and engine logs are never touched. An internal overload `Write(line, logs, now)` makes it testable; extra test `DesktopLogTests`.

## Task 27 — make_icon.ps1 ASCII-only, icon before the csproj (rulings P61, P68)
Done: `make_icon.ps1` is pure ASCII (Windows PowerShell 5.1 reads BOM-less scripts as cp1252). Step 2 ran right after the project and solution wiring of Step 1; `ApplicationIcon` and the `EmbeddedResource` were added to the csproj only once `botmercati.ico` existed. `Program.cs` is in `namespace BotMercati.Desktop`.

## Task 27 — WebView2 WPF reference dropped (MSB3277)
Plan: `dotnet add package Microsoft.Web.WebView2 --version 1.0.2903.40` in a WinForms project.
Reality: the package's build targets reference `Microsoft.Web.WebView2.Wpf.dll` for every .NET 5+ project. It needs WindowsBase 5.0 (WPF), which the WinForms profile lacks, so the Desktop and Tests builds raised warning MSB3277 (WindowsBase 4.0 vs 5.0).
Done: a `DropWebView2Wpf` target (`BeforeTargets="ResolveAssemblyReferences"`) in both csproj files removes that one reference. Core and WinForms WebView2 assemblies are unchanged; the build has 0 warnings and the Wpf dll is no longer copied.

## Task 27 — exit order, window fallback, desktop log lines
Plan: "Esci" → Yes → `StopOwnedEngineAsync`, then exit (cancel the supervisor, hide and dispose the icon, `ExitThread`).
Reality: while the owned engine stops, a still-running watchdog would see it down and start it again (the policy only waits while the process is alive).
Done: once the user has answered Yes or No, the watchdog and the 2 s poll are cancelled first, then the engine is stopped (Yes), then the icon is hidden and disposed and `ExitThread` runs. Cancel still leaves everything running. While it stops, the tooltip reads `Bot Mercati — arresto del motore…`. Session end works the same way, without dialogs.
When WebView2 cannot be used, the window is disposed after its Load. Later "Apri" opens the browser, as the brief says.
`DesktopLog` also writes `App desktop avviata` / `App desktop chiusa`, `Finestra aperta (WebView2 <version>)`, `Motore raggiungibile` / `Motore non raggiungibile` (health changes), the shutdown request and the engine's exit code, and the exception text of a failed watchdog iteration. No URL and no token is ever logged (a blocked or external URL may carry `?token=`).
`StopOwnedEngineAsync` returns true when the owned engine is no longer running, and false when this app started none.

## Task 27 — extra tests
Done: `EngineShutdownTests.Shutdown_LanSession_Refused403LoopbackOnly`: a valid LAN session cookie passes the middleware, and the route still answers 403 `loopback_only`, journals nothing and does not stop the host. `ScheduledTaskProbeMappingTests`: the COM state mapping (4/2 running, 3 ready, 1 or disabled → Disabled, `0x80070002`/`FileNotFoundException` → NotRegistered). `DesktopLogTests` (P18). Pinned brief tests are unchanged.

## Task 28 — scripts saved as UTF-8 with BOM (ruling P61)
Plan: no encoding rule for the delivery scripts.
Reality: Windows PowerShell 5.1 reads BOM-less scripts as cp1252, which breaks strings that hold the em dash, `«»` or accented letters.
Done: `install.ps1` and `uninstall.ps1` are UTF-8 with BOM. `build.ps1` stays pure ASCII. `DeliveryFilesTests.Delivery_NeverUsesKairaResources` also checks that `build.ps1`, `install.ps1`, `uninstall.ps1`, `make_icon.ps1` and `tests/ui/run-ui-checks.ps1` are either pure ASCII or start with the UTF-8 BOM. The test count stays 4.

## Task 28 — publish through staging folders (ruling P69)
Plan: both `dotnet publish` runs wrote into `dist\BotMercati` with `-o $dist`, so the second run silently overwrote shared files. P69 says "with today's pins nothing conflicts".
Reality: the first `build.ps1` run with the literal P69 rule stopped with `File in conflitto tra Engine e Desktop: Microsoft.VisualBasic.dll (10.0.0.0 / 10.1.0.0).` Of the 189 files the two self-contained outputs share, 8 differ. Three of them have different assembly versions, and all three come from the runtime packs, both 8.0.34. The Engine's `runtimepack.Microsoft.NETCore.App.Runtime.win-x64` ships facades: `Microsoft.VisualBasic` 10.0.0.0, `System.Drawing` 4.0.0.0 and `WindowsBase` 4.0.0.0 (16 KB). The Desktop's `runtimepack.Microsoft.WindowsDesktop.App.Runtime.win-x64` ships 10.1.0.0, 8.0.0.0 and 8.0.0.0 (WPF's 2.2 MB `WindowsBase`). Inside the Desktop app, the SDK already resolved this same overlap by keeping the higher versions. Nothing in the Engine output references these three names. In the Desktop output, WPF references `WindowsBase 8.0.0.0`, and `Microsoft.Web.WebView2.Core` references `System.Drawing 4.0.0.0`. "Engine wins" would therefore put 4.0 facades under 8.0 references. The other 5 differences are equal assembly versions (EventLog, EventLog.Messages, Pkcs, Xml, ProtectedData), so the Engine keeps those.
Done: each app is published to `dist\_publish\<project>`. For each Desktop file whose relative path also exists in the Engine output with a different hash, `build.ps1` reads `AssemblyName.GetAssemblyName` on both (a native file gives `$null`). Two managed assemblies with different versions throw `File in conflitto tra Engine e Desktop: <rel> (<engine version> / <desktop version>).` There is one exception: a file that both apps' `deps.json` list under a `runtimepack.*` library (the shared framework). For such a file the higher assembly version is kept, because the binder accepts a higher version. The build prints `Runtime condiviso: <rel> (<engine> / <desktop>), tenuta la <version>.` Any other version difference (a NuGet package, app code) is still refused. The Desktop folder is then copied into `$dist` and the Engine folder over it (robocopy `/E /IS /IT`, so equal-version overlaps always take the Engine copy), and `_publish` is removed. The same-runtime guard runs on the staging folders, before the conflict check. The required-files check, the copies of wwwroot, uninstall and README, `version.txt` and the last line are unchanged. `version.txt` is UTF-8 without BOM. If `git rev-parse` fails, the script throws `git rev-parse non riuscito.`

## Task 28 — -WhatIf changes nothing (ruling P70)
Done: in `install.ps1`, the stop, the copy, both shortcuts, the scheduled task, the Run value and the start each sit inside their own `ShouldProcess` block. The task block also holds `Get-Credential`, the registration, the repetition `Duration` fix-up and the ACL. The health poll and its two messages sit in the same block as `Start-ScheduledTask`. In `uninstall.ps1`, every action calls `ShouldProcess` unconditionally and checks inside its block whether its target exists, so `-WhatIf` lists all 7 actions. With `-RemoveData` under `-WhatIf`, it prints one extra WhatIf line for the data folder and asks for nothing. The admin/identity check, the `Scrivi SI` consent and the closing `Installazione completata` / `Disinstallazione completata` lines are skipped under `-WhatIf`.

## Task 28 — install.ps1 -Source default set in the body
Plan: `param([string]$Source = (Join-Path $PSScriptRoot 'dist\BotMercati'))`.
Reality: under `powershell -File`, Windows PowerShell 5.1 leaves `$PSScriptRoot` empty inside `param()` defaults. The first `install.ps1 -WhatIf` run failed in `Join-Path` (empty `Path`).
Done: `param([string]$Source)`, and the first lines of the body set `if (-not $Source) { $Source = Join-Path $PSScriptRoot 'dist\BotMercati' }`. An explicit `-Source` works as before.

## Task 28 — install/uninstall details
Plan: the elevated identity must equal "the owner of the running `explorer.exe`". `Set-ScheduledTask` fixes the repetition duration. Uninstall removes the folders with one `Remove-Item` each. The prompt asks for `CANCELLA`.
Reality: with several signed-in users there are several `explorer.exe` processes. A task registered with LogonType Password needs its password again on `Set-ScheduledTask`. WebView2 helpers and the just-killed processes can hold files for a moment.
Done: the identity check compares only with the owner of `explorer.exe` in this PowerShell's own session (`SessionId`), so another administrator's elevation over the user's desktop is refused. `Set-ScheduledTask` for the `Duration` fix-up passes the same `-User`/`-Password` as the registration. A cancelled `Get-Credential` counts as one of the 3 attempts. `Motore avviato (versione …)` shows the `version` from `/api/health`. Uninstall removes the app, webview2 and data folders with up to 3 attempts, 2 s apart. `CANCELLA` is matched case-sensitively after trimming, while `SI` stays case-insensitive. Without `CANCELLA` or without `-RemoveData`, uninstall prints `Dati conservati in <data>.`

## Task 28 — README details from the code
Done: the README uses the real labels: tray menu **Apri Bot Mercati**, the **Crea backup ora** button under Impostazioni → Backup, **Salva chiavi** then **Test** under Crypto → Connessione, **Torna alla SIMULAZIONE**. A forgotten app password is reset with the engine stopped as follows: Esci; then, in an administrator PowerShell, `Disable-ScheduledTask` + `Stop-ScheduledTask`; set `"passwordHash": null` in `config.json`; then `Enable-ScheduledTask` + `Start-ScheduledTask`. The task is disabled first because "Esci" does not stop an engine started by the task, and the task's 5-minute repetition would start it again.
## Task 28 — the task is disabled while the app is replaced or removed (review fix round 1)
Plan: `Stop-BotMercati` stopped the engine and called `Stop-ScheduledTask` only.
Reality: the task's own 5-minute repetition (and restart-on-failure) could start the engine again during `robocopy /MIR`, leaving the folder half-updated, or between uninstall's stop and its unregister.
Done: `Stop-BotMercati` (same text in both scripts) stops the desktop, then disables the registered task (only if it is not already disabled), then does the graceful stop, `Stop-ScheduledTask` and the leftover kill. It returns `$true` when it disabled the task. In `install.ps1` the stop, copy, shortcuts and task steps run in `try`/`finally`: when the stop disabled the old task and the new one was not registered (any failure, including 3 refused passwords), `finally` enables the old task again, so a failed upgrade does not leave autostart off. A successful `Register-ScheduledTask -Force` creates the task enabled. Uninstall ignores the return value: the task is disabled by the stop and then unregistered. All of it stays inside the existing `ShouldProcess` blocks, so under `-WhatIf` nothing is disabled or enabled and each script still prints exactly 7 WhatIf lines.

## Task 28 — P69 refinement: runtime packs by library type, file version on equal assembly versions (review fix round 1)
Plan: P69 keeps the Engine copy whenever the assembly versions are equal. The fix-up above recognised runtime-pack files by the `runtimepack.*` name prefix only.
Done: a file counts as shared framework only when its deps.json library name starts with `runtimepack.` **and** `libraries.<name>.type` is `runtimepack`. When two managed copies have equal assembly versions and different content, the higher file version is kept, which is the SDK's own conflict rule. A tie, or a native file without an assembly version, keeps the Engine copy as before. The build prints `Stessa versione: <rel> (<version>, file <engine> / <desktop>), tenuta la copia del Desktop|dell'Engine.` Today this keeps the Desktop copies (8.0.3426) of `System.Diagnostics.EventLog`, `System.Security.Cryptography.Pkcs`, `System.Security.Cryptography.Xml` and `System.Security.Cryptography.ProtectedData`. The Engine copies are 8.0.1525 and 8.0.3226 (ASP.NET Core pack) and 8.0.23 (NuGet 8.0.0); all are assembly version 8.0.0.0. `System.Diagnostics.EventLog.Messages.dll` is 8.0.0.0 in both, with no file version (a tie), so the Engine copy is kept.

## Task 28 — review fix round 1 minors (controller rulings)
Done:
- `uninstall.ps1` also sets `[Environment]::CurrentDirectory = $env:TEMP`, so a child process started from inside `$App` can delete it.
- Before each registration attempt, `install.ps1` compares the SID of `$cred.UserName` with `WindowsIdentity.GetCurrent().User`. A different or unknown account warns `La password deve essere quella dell'utente che usa Bot Mercati.` and uses one of the 3 attempts. The task ACL uses that same SID.
- The install consent has one more line: `Se è un aggiornamento, prima chiude l'app e ferma il motore: gli stop di emergenza già piazzati restano sull'exchange.` The README "Aggiornamento" says the same.
- Both scripts now make one `ShouldProcess(` call per shortcut instead of a loop, so each WhatIf line has its own call.
- New test `DeliveryFilesTests.WhatIf_SevenActionsEach_StopAndHealthPollOnlyInsideShouldProcess`, a static check that ignores comment lines:
  - install.ps1 and uninstall.ps1 each have exactly 7 `ShouldProcess(` calls. Uninstall's P70 `-RemoveData` data-folder call is excluded from the 7 and pinned as exactly one `ShouldProcess($Data`.
  - Every `Stop-BotMercati` call lies inside a ShouldProcess block.
  - `/api/health` lies only inside the ShouldProcess block that holds `Start-ScheduledTask`.
  - The test count is now 5.
- README "Disinstallazione":
  - Before uninstalling after using REALE: press STOP, remove the emergency stops, close the positions on the exchange (or keep them knowing nobody watches them) and return to SIMULAZIONE.
  - Afterwards, `Remove-NetFirewallRule -DisplayName "Bot Mercati LAN"` if the LAN rule was created.

## Task 29 — GUI steps through the API (Phase 1, controller instruction)
Plan: Steps 3, 4, 10 and 11 click the window and the tray menu (Impostazioni → Sicurezza, Crypto → Salva / `Avvia bot`, tray `Esci` → `Sì`) and read the tray tooltip.
Reality: the verification ran without anyone at the screen, so nothing could be clicked.
Done: each click used its documented API equivalent with the token from the `bm-token` meta and `Origin: http://127.0.0.1:8790`, and the log marks it "equivalente API":
- password: `PUT /api/settings/security`;
- crypto rules: `PUT /api/crypto/settings` with the password;
- start: `POST /api/bot/start`;
- `Esci` → `Sì`: `Stop-Process` of the desktop, then `POST /api/engine/shutdown` (202), with the engine's exit code checked.
The tooltip text is derived from `/api/status` through `TrayText.Tooltip`. `08-tray.png` waits for the user.

## Task 29 — screenshots through the DevTools protocol (Step 7)
Plan: `brave.exe --headless=new … --timeout=12000 --screenshot=… http://127.0.0.1:8790/#/<view>`, one call per view.
Reality: Brave 158 headless never wrote the PNG for the app pages and did not exit, `--timeout` included (the same command on `/api/health` finished in 0,6 s). The app keeps an SSE stream open. Without a click, Simulazioni could not show the Step 6 result either.
Done: the same headless Brave, with the same throw-away `--user-data-dir=%TEMP%\bm-shots`, was driven through `--remote-debugging-port=9333` on 127.0.0.1:
- each view loads fresh at 1440×900 and gets 9 s to load its data;
- Simulazioni opens the newest Storico row;
- the viewport then grows to the height of the scrolling `.view` (at most 4000 px), so each PNG shows the whole view, for example the risk limits in Impostazioni;
- `Page.captureScreenshot` writes the PNG;
- only that instance's process tree is stopped, never the user's Brave.

## Final review — assigned holdings (F1, ruling to tell the user)
Plan: an assigned holding became a live position whose AverageEntryPrice is the tax cost (`new PositionState(symbol, delta, cost, cost, 0, 0, strategy, true)`); stop, emergency stop, take-profit, the weight trim and the halts treated it like a bot purchase.
Reality: a cost far above the market sold the whole holding on the first cycle; a cost of 0 fired the +2R/+3R take-profits within minutes (taxed on the whole proceeds); the weight trim sold 500 € a day of a holding larger than the budget; a 1 % move of a holding worth 10× the budget halted the bot. Assigned holdings exist only in REALE, so SIMULAZIONE never showed it.
Done (ruling): assigned coins are capital handed to the bot for protection.
- Exits are measured from the hand-over price. `PositionState` has a new optional `ExitReference` (nullable column `exit_reference` in `positions` and `stock_positions`, migration 2). ExitRules uses `anchor = ExitReference ?? AverageEntryPrice` for the stop, the emergency stop, the take-profit levels and the "stop iniziale"/"trailing stop" wording.
- `CryptoBot.GiveStop` now takes the quote: when it gives the ATR stop to a position without a reference it also sets `ExitReference = HighestPriceSinceEntry = Last`, in the same write. A larger assigned quantity keeps the reference; a new assigned position is anchored on its first cycle.
- Weight rules never sell assigned coins: the strategies see `PositionValuesEur` without `min(position, Σ assigned of the asset) × price`, and a non-protective `Rebalance` sell is capped at `position − assigned` (skipped at ≤ 0). The below-SMA half sale is a `Rebalance` order, so it too leaves the assigned coins alone. StopExit, EmergencyStop and TakeProfit still cover the whole position.
- The halts (live account only) use `BudgetEur + Σ assigned × (ExitReference ?? Last)` as their base; order checks keep `BudgetEur`.
- The tax cost stays only in the cost ledger (`Reconciler.CostLedger`). The −20 %/−35 % review alerts still compare with the average entry (tax) price.
- Stocks: a `manual` or `csv` holding switched to "Gestita dal bot" is anchored at Last (and its highest price reset) when it gets its stop.
- A bot-bought trend position has no reference and behaves exactly as before.
Tests: `ExitRulesTests.ExitReference_AnchorsStopEmergencyStopTakeProfitAndWording`; CryptoBotTests `AssignedHolding_CostAboveTheMarket_…`, `AssignedHolding_CostZero_…`, `AssignedHolding_TwentyTimesTheBudget_…`, `AssignedHolding_RebalanceSellNeverSellsAssignedCoins`, `BotBoughtTrendPosition_NoExitReference_SameStopsAsBefore`; `StockAdvisorTests.CsvHolding_SwitchedToManaged_AnchoredAtLast`.

## Final review — one transaction per fill and per stock execution (F2)
Plan: every repository call opened its own connection; ApplyFill wrote the fill row, the realization, the order and the position in four commits, and MarkExecuted wrote the suggestion state, the position and the realization in three.
Reality: the fill row is the idempotency key, so a crash in between (13 unclean shutdowns in 90 days on NERV) left coins with no position, a phantom position or a missing realization, for good.
Done: `Db.InTransaction(Action)` opens one connection, runs `BEGIN IMMEDIATE` and keeps (Db, connection, transaction) in a `[ThreadStatic]` slot; a nested call joins it. Every repository call goes through `Db.Lease()`, which returns the ambient connection (not closed on dispose) or a fresh one, and enlists the command in the ambient transaction. The three methods that opened their own transaction (candles, FX, carried losses) now use `InTransaction`. `Reconciler.ApplyFill` writes the fill, the realization, the order and the position in one transaction and journals (fill line, uncovered-sale alert) after the commit; the tax of the fill is computed after the commit. `StockAdvisor.MarkExecutedCoreAsync` reads the FX rate first and writes the state change, the position and the realization in one transaction, journaling after the commit. `Repositories.Db` exposes the database for this.
Tests: `CryptoBotTests.ApplyFill_CrashBeforeThePositionWrite_PersistsNothing_NextSyncAppliesOnce`, `StockAdvisorTests.MarkExecuted_CrashOnThePositionWrite_SuggestionStaysPending_NoRealization`. The fault hook is `EngineFixture.FailWrites(table)`: SQLite triggers that `RAISE(ABORT)` on insert and update until disposed (no production hook).

## Final review — schema migration 2
Plan: one schema version.
Done: migration 2 adds `positions.exit_reference`, `positions.below_sma_sold_on`, the same two columns on `stock_positions`, `fills.trade_id`, `tax_realizations.suggestion_id` and `tax_realizations.managed` (F21/F23), and the table `stock_lots(id, symbol, date, quantity, cost_eur, source, suggestion_id)` with one lot per existing stock position (OpenedOn, Quantity, Quantity × AverageCostEur), computed in decimal by a code step of the migration (migrations may now carry one). Old rows keep nulls. The pinned `DbTests.Migrate_CreatesSchema_Idempotent_Wal` asserted schema version 1: it now asserts 2 and lists `stock_lots` (forced by the migration the fix list requires).

## Final review — fill key with the trade id (F3)
Plan: `fill_key = clientOrderId|time_ms|qty|price|paper`.
Reality: two equal trades of one order in the same millisecond (a marketable limit matching two resting makers) merged into one: quantity, fee, cost and emergency-stop size were understated with no alert.
Done: `Fill` has an optional `TradeId`, stored in the new `fills.trade_id`. ccxt fills take `t.id`; the paper adapter numbers its fills `paper-{n}` with the counter persisted in its kv snapshot (never reset, also across a paper reset); FakeExchange numbers them too. The key is `{clientOrderId}|t:{TradeId}|{paper}` when the id is known, else the old composite key. `Add` and `Exists` also treat a fill as stored when a row with the old composite key exists, so a fill stored before the upgrade and fetched again with an id is not applied twice.
Tests: `CryptoBotTests.TwoEqualTradesOfOneOrder_SameMillisecond_BothApplied`, `LegacyKeyFill_FetchedAgainWithATradeId_NotAppliedAgain`.

## Final review — daily candle cache (F4)
Plan (P31): a failed refresh keeps the cached set; only completed candles reach the strategies.
Reality: the kept set was fetched on the previous day's first cycle and held that day's candle in progress; the filter `Time + 1 d ≤ now` then took it as complete, the strategy ran on it and the eval marker hid the real candle. A short or empty fetch was cached for the whole day, losing its decision. Stocks did the same with yesterday's set after a 429.
Done:
- Crypto: a candle counts as completed only if `Time + 1 d ≤ FetchedAt` of its set (and ≤ now). A fetch becomes the day's set only when it holds UTC yesterday's candle; otherwise what came back is still stored, the previous set and its fetch time stay, and the fetch is retried at most every 5 minutes (a per-key next-retry time, also after an error). With no previous set the symbol gets no candles (the existing "candele giornaliere mancanti" alert) until a complete fetch arrives.
- Stocks: completed = before the Rome day of the fetch. When the set in memory was fetched on an earlier day, no decision is made for the symbol and one `decision` per symbol and day says `storico di oggi non disponibile per {symbol}: decisione rinviata`; the 15-minute retry stays. A symbol with no history at all is unchanged (the strategy runs on no candles, as the pinned `Pac_LowerCaseWatchlist_DoesNotRepeatTheNextDay` needs).
- The P31 entry above is corrected.
Tests: `CryptoBotTests.DailyCandles_RefetchFails_KeptSetNeverFeedsYesterdaysPartialCandle`, `DailyCandles_ShortFetch_NotCachedForTheDay_DecisionRunsOnYesterdaySameDay`; `StockAdvisorTests.Refetch_ReturnsNothing_NoSuggestionThatDay_OneDecision`.

## Final review — below-SMA half sale once per episode (F5, pinned test changed)
Plan: the half sale fired only on the crossing candle (`closes[^2] ≥ sma[^2] && closes[^1] < sma[^1]`), and a halt, anomaly or spread refusal used up the daily marker.
Reality: a day of downtime, a STOP over a weekend or a refusal lost the exit for that episode; the backtester evaluates every candle, so backtest and live diverged.
Done:
- `TrendAtrStrategy` computes the episode start (the date of the first close of the trailing run of closes below the SMA) and sells half when the last close is below the SMA and `BelowSmaSoldOn` is null or older than that start, after ExitRules and before the trim. The reason is `TrendAtrStrategy.BelowSmaReason = "chiusura sotto SMA200"`; the signal carries `EpisodeStart` (new optional `Signal` field).
- `PositionState.BelowSmaSoldOn` (column `below_sma_sold_on`) is set to the episode start by CryptoBot when the sale's ack is not Rejected, by StockAdvisor when it creates the suggestion and by the Backtester when it executes the sale. An unfilled below-SMA sale cancelled as no longer marketable (F10) clears it, so the next daily decision may place it again.
- CryptoBot treats `pausa per prezzi anomali`, `spread troppo ampio` and (F7) `prezzi anomali su questo simbolo` as postponing reasons: the signal is re-run, not used up.
- Upgrade note: a paper position already past the crossing day with its half sale done has no mark, so it may sell one more half once.
The pinned `TrendAtrStrategyTests.BelowSma_SellsHalfOnlyOnCrossingDay` became `BelowSma_SellsHalfOncePerEpisode`: the next candle still below the SMA now sells unless the episode is marked as sold, and a new episode sells again. Other tests: BacktesterTests `BelowSma_SellsHalfOnTheDayAfterTheCrossing_OncePerEpisode`; CryptoBotTests `BelowSma_CrossingCandleMissed_HalfSaleOnTheNextEvaluation`, `BelowSma_RefusedWhileHaltedOnTheCrossingDay_SellsAfterTheUnhalt`, `DailyEntry_RefusedForAnAnomalyPause_RerunAfterThePause`; `StockAdvisorTests.BelowSmaSuggestion_UsesUpTheEpisode`.

## Final review — PAC on calendar dates (F6, pinned test changed)
Plan: due when `now − lastBuy ≥ EveryDays` days.
Reality: lastBuy is the fill time, always a few seconds after the evaluation that placed it, so the next evaluation (same offset after 00:00 UTC) was seconds short and the buy slipped a day: a daily PAC bought every other day.
Done: due when the UTC calendar dates differ by at least `EveryDays` (also for the stock PAC). The pinned case in `PacRebalanceStrategyTests.Pac_BuysWhenNeverBoughtOrDue_NeverSells` (last buy 7 days minus 1 minute ago) now expects a buy; a 6-date case expects none. New `CryptoBotTests.Pac_BuysEveryNDays_FillSecondsAfterThePlacement` (EveryDays 7 → days 0, 7, 14; EveryDays 1 → every day).

## Final review — stop exits and anomalous prices (F7)
Plan: the plan's `AnomalyPause_RefusesNonProtective` let every protective order through an anomaly.
Reality: spec section 4 forbids orders on anomalous (flash-crash) prices; the tick that starts a pause could send a whole-position StopExit at the bottom of the wick, uncapped and with no depth check.
Done: `RiskContext` has an optional `SymbolAnomalous`. `RiskManager.Check` refuses a StopExit (never an EmergencyStop) on it, after the invalid-quote rule, with `prezzi anomali su questo simbolo: uscita rinviata`. CryptoBot passes `IsAnomalous` of that symbol's own price window, not the global pause, so one coin's spike never delays the others' stops; the reason postpones, so the stop is re-checked every cycle and goes out once the window no longer holds the spike and the price is still below the stop.
Trade-off: in a real crash the stop exit can wait up to about 5 minutes (AnomalyWindowMinutes); the resting emergency stop keeps covering REALE meanwhile.
Tests: `RiskManagerTests.SymbolAnomalous_PostponesStopExit_NeverTheEmergencyStop`; CryptoBotTests `StopExit_PostponedWhileTheSymbolIsAnomalous_ExitsOnceTheSpikeLeavesTheWindow`, `StopExit_WickRecovered_NoSale`.

## Final review — budget and assigned-holding edits move the halt references (F8)
Plan: equity = BudgetEur + Σ fill cash + positions, while `bot.peak:{acct}` and `bot.daystart:{acct}:{date}` never moved on a configuration change.
Reality: halving the budget, or unassigning a holding, halted the bot; an old `bot.peak:live` halted a later REALE with a smaller budget on its first cycle.
Done (same reasoning as ruling C02): inside the crypto settings edit, the budget delta shifts the existing peak and today's day start of both accounts, and `Σ Δquantity × price` of the holding changes (the hub's last fresh price, else the unit cost) shifts the live ones; one `config` line names the shift. `LiveGate.Activate` deletes `bot.peak:live` and today's live day start after the switch. Helper `HaltReferences` (BotState.cs).
Tests: ApiRulingsTests `BudgetHalved_NoPositions_NoHaltThatDayOrTheNext`, `Unassigning550EurOfBtc_NoHalt`, `RealTradingLoss_StillHalts`; `LiveGateTests.Activate_ForgetsAnOldLivePeak_FirstLiveCycleDoesNotHalt`.

## Final review — cash reserved for buys (F9)
Plan: `c.Cash` was computed once per cycle from fills only.
Reality: every symbol saw the same cash and open buys were not subtracted, so the bot could spend beyond its budget (in REALE, the user's other EUR).
Done: at the start of the cycle the cash available to strategies and orders excludes the remaining notional of the account's open buys × (1 + 0.25 %) (no crypto fee rate is configured, so Bitvavo's base taker fee is the reserve); equity keeps it. Each placed, non-rejected buy lowers the cash at once. A buy is clamped to the cash left and, when the clamp takes it below the exchange minimum, skipped with no client id used and one `decision` per symbol and day.
Tests: `CryptoBotTests.Pac100OnTwoSymbols_150OfCash_OneBuy`, `OpenUnfilledBuy_Reserved_NextBuyAtMost50`.

## Final review — unfilled exits (F10)
Plan: one open order per symbol and purpose; ids k ≤ first + 4.
Reality: a StopExit, TakeProfit or Rebalance limit at bid × 0,995 left above a falling market stayed open for good, and the emergency stop, sized `position − open sells`, covered nothing.
Done: each running cycle, per symbol and before the decisions, an open StopExit whose limit is above the bid, or that survived a cycle, is cancelled (only on a confirmed cancel, and only after the replacement passed the risk checks) and placed again at the current marketable limit with the next id; the exit stays committed even if the price bounced. StopExit may use 50 ids per symbol and day. Open TakeProfit and Rebalance sells whose limit is above the bid are cancelled with one `decision` each; the live rules or the next daily decision re-fire them, and the emergency-stop refresh of the same cycle covers the freed coins.
Tests: `CryptoBotTests.UnfilledStopExit_BidBelowItsLimit_CancelledAndReplacedAtTheNewBid`, `StaleTakeProfit_Cancelled_EmergencyStopCoversTheWholePositionAgain`.

## Final review — STOP keeps the emergency stops covering (F11, controller ruling, pinned test changed)
Plan: a stopped cycle only retried the STOP cancels.
Reality: STOP cancels the take-profits and rebalance sells that the emergency stop was sized around, and an entry filled while stopped got no stop at all; spec 17.4 asks for an emergency stop on every real position, which STOP keeps.
Done (ruling): in REALE, after the STOP cancel retry, a stopped cycle reads quotes for the live positions only and runs a coverage-only pass of `RefreshEmergencyStopAsync`: a live position with a stop whose open emergency stops hold less than `RoundAmount(position − open sells)` gets a replacement for the remainder at the existing stop price (no ratchet while stopped), or a new one at the computed price. The risk guards and the 15-minute retry throttle still apply. Nothing else is traded while stopped.
The pinned `CryptoBotTests.Stop_CancelsEntriesKeepsEmergencyStops` now expects, at its stopped cycle, a replacement emergency stop for quantity 1 at 87 and the old one cancelled (it previously expected nothing new). New `EntryFilledDuringStop_EmergencyStopPlacedOnTheNextStoppedCycle`.

## Final review — leaving REALE (F12)
Plan: "Rimuovi stop di emergenza" cancelled the current mode's stops and recorded nothing; the reconciler synced only the current account.
Reality: a running REALE cycle placed them again within a minute; after "Torna alla SIMULAZIONE" nothing live was cancelled and the live rows blocked unassigning holdings and changing exchange; a REALE stop that filled while in SIMULAZIONE was never imported or notified.
Done:
- `POST /api/bot/remove-emergency-stops` answers 409 `bot_running` (`Ferma il bot prima di rimuovere gli stop di emergenza.`) while running in REALE; otherwise it cancels the live emergency stops whatever the mode, through the live adapter (no keys → 422 as before), and records kv `es.removed`: the stopped coverage pass (F11) places nothing until the next Avvia. A leftover paper emergency-stop row is cancelled too (SIMULAZIONE never places one, P32; the pinned `BotRoutes_UnhaltRemoveStops_…` seeds one). The UI disables the button while running in REALE and shows the reason.
- While in SIMULAZIONE with live open orders or positions, every cycle also syncs the live fills and orders (`Reconciler.SyncAccountAsync(isPaper: false)`); a failure is one `alert` per streak and never blocks the paper cycle; without keys it does nothing.
- The fill journal data carries `isPaper`; NotificationHub sends `REALE: …` by the fill's own account (older entries without it fall back to the mode).
Tests: ApiRulingsTests `RemoveEmergencyStops_RunningInReale_409_NothingCancelled`, `RemoveEmergencyStops_AfterSwitchingToPaper_CancelsTheLiveOnes`; CryptoBotTests `LiveEmergencyStopFill_WhileInPaper_Imported_RealeNotification`, `RemovedEmergencyStops_NotReplacedWhileStopped_BackAfterStart`; `crypto.test.mjs`.

## Final review — a missing REALE emergency stop is shown and pushed (F13)
Plan: `emergencyStopPrice = open stop ?? computed`; emergency-stop and stop-exit failures were `decision` lines.
Reality: a rejected, below-minimum, removed or never-placed stop still showed a price, and the failures reached neither Telegram nor the HUD (spec 17.4, anti-goal 4).
Done: `PositionDto` has `emergencyStopPlaced` (null in SIMULAZIONE and without a stop). In REALE the price comes only from an open emergency-stop order; the UI shows `non piazzato` in the danger colour when it is false. An exchange rejection of the emergency stop keeps its `decision` line (the pinned `RejectedEmergencyStop_RetriedAtMostEvery15Minutes` counts it) and adds an `alert` `Stop di emergenza su {symbol} non piazzato: rifiutato dall'exchange (…)`, with the existing per-symbol/error/day dedupe; "Stop di emergenza su {symbol} non piazzabile" (below the minimum), the risk refusal that leaves no stop at all, and StopExit rejections (deduped per symbol, error and day) are now `alert` lines.
Test: `ApiRulingsTests.RejectedEmergencyStop_ShownAsNotPlaced_OneAlert_ThenTheOpenStopShowsItsPrice`; `crypto.test.mjs`.

## Final review — one failing fill fetch no longer stops the crypto loop (F14)
Plan: any exception of `GetFillsSinceAsync` aborted the sync and the cycle, before the quote, halt, StopExit and emergency-stop steps.
Reality: a delisted market (BadSymbol) or one malformed trade did it every cycle.
Done:
- The ccxt adapter skips a symbol absent from the markets it has already loaded (no extra request) or answering BadSymbol, and a trade it cannot read, with one `alert` per symbol or trade id through a journal sink (`ExchangeProvider` passes the engine's Journal); other errors are unchanged.
- When the sync of an already reconciled account fails with a non-transient ExchangeException, the cycle runs protective-only (quotes, StopExit, emergency stops; no daily decision, take-profit, rebalance or PAC) and journals once per streak `Sincronizzazione delle esecuzioni non riuscita: solo uscite protettive finché non torna (…)` as an alert. A transient (network) failure still fails the cycle as before, so the runner's one alert per outage stays (pinned `BotRunnerTests.Startup_ReconcileFails_…`).
Tests: `CryptoBotTests.FillSyncFails_ProtectiveOnly_StopExitPlaced_NoEntry_JournaledOncePerStreak`; `CcxtExchangeAdapterTests.Fills_DelistedSymbolAndMalformedTrade_Skipped_OneAlertEach_OthersApplied`.

## Final review — one strategy per position (F15)
Plan: the daily decision always ran the configured strategy on the existing position.
Reality: after PAC → Trend the trend sold PAC coins (SMA half sale, trim); after Trend → PAC the PAC bought into the trend position, which the trailing stop later sold (against spec 17.3).
Done: when a position exists and its `StrategyId` differs from the configured strategy, the daily strategy is skipped for that symbol (no marker) and one `decision` per symbol and day says `{symbol}: posizione della strategia {owner}, la strategia {new} non la gestisce`. Only the owner's exits apply: `trend` → the live ExitRules (crypto) or ExitRules on the quote (stocks); `pac`, `rebalance`, `manual` → none. Nothing is ever bought into it. The owner is compared with the configured strategy kind, which equals `strategy.Id` for every real strategy (tests that inject a scripted strategy keep the configured kind). PUT crypto and stock settings return the warning `Le posizioni esistenti restano della strategia precedente: escono solo con le sue regole o a mano` when such positions exist (`StockSettingsDto` gained an optional `warnings`).
Tests: CryptoBotTests `SwitchPacToTrend_PacPositionBelowSmaAndOverweight_NotSold_OneDecisionPerDay`, `SwitchTrendToPac_NoPacBuyIntoTheTrendPosition`; `StockAdvisorTests.PositionOfAnotherStrategy_NotTradedByTheConfiguredOne_OwnerExitsStillApply`; `ApiRulingsTests.StrategySwitch_WithPositionsOfTheOldStrategy_Warns`.

## Final review — dust after a full exit (F16)
Plan: a position was deleted only at quantity ≤ 0.
Reality: with the fee charged in coins (OKX, Binance) a full exit, floored to the amount step, left a remainder that could never be sold, kept the emergency stop "non piazzabile" and blocked every new trend entry.
Done: with no open order on the symbol, a position that is the remainder of the bot's own sale (the symbol's latest fill on the account is a sell) and that the exchange would refuse (`RoundAmount(quantity) == 0` or below the minimum at the bid) is deleted with kv `crypto.review`, journaled as `Residuo trascurabile di {qty} {symbol} rimosso dalla posizione del bot (sotto il minimo dell'exchange)`. The cost ledger is untouched. The "latest fill is a sell" condition is an addition: a small seeded or assigned position is never removed (the pinned `BelowMinimum_SkippedWithReason_NotRetried` holds such a position).
Test: `CryptoBotTests.FeeInBaseBuy_ThenFullStopExit_ResidueRemoved_NewEntryAllowed`.

## Final review — REALE order paths and Bitvavo "not found" (F17)
Plan: `FindOrderAsync` counted `OrderNotFound` from the client-id lookup as "closed orders checked".
Reality: Bitvavo has no `fetchClosedOrders`; if its client-id lookup sees open orders only, an "esito incerto" order that filled at once was marked Cancelled and bought again.
Done:
- Checked offline on `ccxt.bitvavo` (constructor only): `has.fetchOrders` is true, `has.fetchClosedOrders` is not. When an exchange lacks `fetchClosedOrders` but has `fetchOrders`, `FindOrderAsync` also scans `FetchOrders(symbol, now − 7 d)`; "closed orders checked" comes only from a successful closed or history scan, and `OrderNotFound` alone counts only on an exchange with neither.
- Before marking Cancelled an order with no exchange order id, the reconciler checks whether this sync saw `ext-` trades on its symbol and side after it was created; then it stays Pending with one `alert`.
- README "Prima volta in REALE": not tested against the exchange during development; small budget and Importo massimo per ordine (e.g. 50 €) at first; check the first order and emergency stop on the exchange website; on OKX check that an emergency-stop execution appears in the Diario as "Eseguito".
- The opt-in `BitvavoPublicSmokeTests` (still skipped unless `BOTMERCATI_LIVE_TESTS=1`) gains `BitvavoPublic_PriceAndAmountPrecision`: BTC/EUR and ETH/EUR rules, decimals in 0..8, no price tick above 1, values printed.
Tests: CcxtExchangeAdapterTests `Bitvavo_HasFetchOrders_NotFetchClosedOrders_CheckedOffline`, `FindOrder_OrderNotFoundButTheHistoryListsIt_ReturnsTheFill_NullOnlyAfterTheHistoryScan`; CryptoBotTests `UncertainOrderMissing_ExtTradeSameSideAfterIt_StaysPending_OneAlert`, `UncertainOrderMissing_NoExtTrades_MarkedCancelled`.

## Final review — number parsing (F18, pinned tests extended)
Plan: `[0-9]{1,3}(\.[0-9]{3})+` accepted any first group; a comma CSV tried the invariant number first.
Reality: "0.123" became 123 (assigned BTC quantities, executed prices and quantities, budgets, `;` CSV files), and in a comma CSV "1.200" became 1,2 with no row error.
Done: both parsers (`ItalianNumber.TryParseDecimal`, `format.js parseNumber`) require a non-zero first group, `^[+-]?(?:[1-9][0-9]{0,2}(?:\.[0-9]{3})+|[0-9]+)(?:,[0-9]+)?$`: "0.123", "0.500", "00.123" are rejected, not misread. In a comma CSV a quantity, cost or fee like "1.200" is a row error `Riga N: numero ambiguo "1.200": usa ; come separatore o scrivi 1200`. The ambiguity rule also requires a non-zero first group (`^[+-]?[1-9]\d{0,2}(\.\d{3})+$`), a refinement of the fix list's `\d{1,3}`: "0.123" in a comma file can only mean 0,123 and is accepted. "1.5" and quoted Italian values ("1.234,50") still work in comma files. The CSV hint in Azioni says that a `,` file needs plain numbers without thousands dots. The pinned `ItalianNumberTests.TryParseDecimal_Invalid`, `format.test.mjs` (parseNumber) and `CsvImportTests` gained the new cases (no existing case changed).


## Final review — stock lots and the regime's cost method (F19)
Plan: a stock sale cost `quantity × AverageCostEur` whatever the regime.
Reality: spec section 10, `CostLedgerFactory.MethodFor`, the backtester and the UI label all say LIFO for a non-fund in Dichiarativo; partial sales in Dichiarativo had wrong gains and taxes.
Done: the new table `stock_lots(id, symbol, date, quantity, cost_eur, source, suggestion_id)` holds every purchase: migration 2 creates one lot per existing position, `AddHoldingAsync` and buy executions insert one. A sale replays the symbol's lots in (date, id) order (P28) through `CostLedgerFactory.Create(MethodFor(regime, category))` and reduces them: LIFO newest first, weighted average every lot by the same fraction (the last lot takes the decimal rounding). The sell-suggestion tax preview uses the same computation without writing. The position's `AverageCostEur` is the weighted average of the lots left. A holding with fewer lots than shares (seeded before lots existed) gets the missing quantity as one lot at `OpenedOn`. All writes run in the F2 transaction.
Tests: StockAdvisorTests `Dichiarativo_SellUsesLifo_RemainingLotIsTheOldest` (10 @ 100 € and 10 @ 200 €, sell 10 → cost 2 000 €), `Amministrato_SellUsesTheWeightedAverage` (1 500 €), `FundInDichiarativo_UsesTheWeightedAverage`, `Migration2_OneLotPerExistingPosition`.

## Final review — expired stock suggestions (F20)
Plan: only a Pending suggestion could be confirmed.
Reality: a sale made at the broker before the close but confirmed in the evening could never be recorded (409 "già confermato o ignorato", Telegram "Ordine già gestito."); the UI had no Scaduti tab and expiry sent no SSE event.
Done: `/executed` and Telegram's Eseguito accept Pending or Expired; an Expired one needs an execution time not after its validity and a confirmation within 7 days of it, otherwise 409 `expired` with `Ordine scaduto da più di 7 giorni: registra la vendita dalla posizione` (a later execution time is a 422). Without an explicit time an expired order is recorded at its validity end (Telegram too). `state=expired` is accepted by the GET filter, the label is `Scaduto`, Azioni has a "Scaduti" tab with Eseguito. `StockAdvisor.SuggestionChanged` (expired, executed, ignored, corrected) is published on SSE as `suggestion`, like a new suggestion.
Tests: `StockAdvisorTests.ExpiredSuggestion_ExecutedBeforeItsValidity_Recorded_SevenDaysLaterRefused_ExpiryPublished`, `ApiRulingsTests.ExpiredSuggestion_SevenDaysLate_409Expired_DistinctFromAlreadyAnswered`, `azioni.test.mjs`.

## Final review — correcting an executed suggestion (F21)
Plan: none (spec 17.6 "Eseguito al prezzo suggerito, correggibile poi in UI").
Reality: Telegram's Eseguito records the suggested values and tells the user to correct them in the app, but nothing could.
Done: `SuggestionDto` carries `executedPrice`, `executedQuantity`, `executedFeesEur`, `executedAt` (shown in Eseguiti). `POST /api/stocks/suggestions/{id}/correct {price, quantity, feesEur, executedAt}` runs under the advisor gate in one transaction: a buy replaces its lot (linked by `suggestion_id`) and recomputes the position's quantity and averages; it is refused (422) once a later sale took part of that lot. A sell puts back the lots it took (stored in kv `stock.sale:{id}` at execution), deletes its realization (`tax_realizations.suggestion_id`) and applies the corrected sale to today's lots; more than was held is a 422. Not executed → 409 `not_executed`. Journal `manual`: `Ordine {id} corretto: …`. Azioni has a "Correggi" button on executed rows (same modal as Eseguito, with the date).
Tests: StockAdvisorTests `CorrectedBuy_SameAsADirectExecutionAtTheCorrectedValues`, `CorrectedSell_RealizationReplacedNotDuplicated`; `ApiRulingsTests.CorrectRoute_ExecutedValuesShown_NotExecuted409`.

## Final review — editable stock portfolio (F22)
Plan: GET, POST, PATCH(managedByBot) and the additive CSV import only.
Reality: a typo, a second import of the same export or shares sold at the broker could never be fixed; monitored holdings the user sold kept raising review alerts.
Done (advisor gate, one transaction each, journaled as `manual`):
- `DELETE /api/stocks/portfolio/{id}` removes the holding, its lots and its review state (the UI asks first).
- `PATCH /api/stocks/portfolio/{id}` also takes `quantity`, `averageCostEur`, `openedOn`: the lots become one lot at the new values; 409 `suggestion_pending` while a Pending suggestion exists for the symbol. `managedByBot` works as before (both can be sent).
- `POST /api/stocks/portfolio/{id}/sale {quantity, price, feesEur, date}` books a realization like an execution (FX of the date, P22), reduces lots and position, deletes it at 0; a date in the future is a 422.
- CSV import `?mode=snapshot`: the file's rows are merged per symbol and an existing csv-source holding is set to them (a manual or bot holding is still added to). The default (`add`) stays additive and warns `{symbol} era già in portafoglio: quantità sommate`; `ImportResultDto` gained `warnings`.
- Azioni: "Modifica", "Registra vendita" and "Rimuovi" on each portfolio row, and the import mode next to the file.
Tests: StockAdvisorTests `DeleteEditAndManualSale_OfAHolding`, `EditRefused_WhileASuggestionIsPending`; `ApiRulingsTests.PortfolioRoutes_DeleteEditSale_SnapshotImportTwiceKeepsTheQuantities`.

## Final review — stock budget halts (F23)
Plan (Task 19 brief): a constant RiskContext, so the stock halts never ran.
Reality: spec 17.1 lists both halts for each market's budget.
Done: stock equity = BudgetEur + Σ (proceeds − cost − fees) of realizations of suggestions or bot-managed positions (`tax_realizations.managed`, `suggestion_id`) + Σ managed (quote × FX × quantity − quantity × AverageCostEur). With a managed position lacking a fresh quote or an FX rate the check is skipped for that cycle. Peak and day start live in kv `bot.peak:stocks` and `bot.daystart:stocks:{Rome date}`; `CheckHaltConditions` runs once per stock cycle. A trigger sets kv `stocks.halted` and the reason and journals `halt`: `Azioni: blocco di rischio: {reason}. Nuovi acquisti non suggeriti; le vendite restano.` (Telegram). BuildSuggestion passes the halt for buys only, so sale suggestions continue. `/api/bot/unhalt` clears both markets and restarts both references. `StatusDto` has `stocksHalted`/`stocksHaltReason`; app.js shows a banner with Sblocca and the HUD an alert. A stock budget edit shifts the stock references (the F8 rule).
Tests: `StockAdvisorTests.ManagedPositionsDown4PctOfTheBudget_Halt_NoBuys_SalesContinue_UnhaltClears`, `ApiRulingsTests.StockBudgetEdit_DoesNotHalt_UnhaltClearsTheStockHalt_StatusShowsIt`.

## Final review — execution modal currency and date (M20, done with group C)
Done: the Eseguito modal (shared with the F21 correction) labels the price `Prezzo (€)` or `Prezzo (USD)` from the symbol (`format.currencyOf`, also used by `format.price`), adds `Data esecuzione` (default today in Rome, or the validity day of an expired order) and sends `executedAt` as 12:00 Rome of that day when it is not today. The CSV hint is corrected in "Final review residual — CSV hint in euro (R2)"; before that it did not say €.

## Final review — holes in the backtest candle cache (F24)
Plan: the loader took the cache as complete when its first and last candles were within 4 days of the period's ends.
Reality: a cache holding 2019–2021 plus the bot's last 400 days passed the check, and the backtest (which counts toward the REALE gate) ran across a multi-year hole; the adapter's page cap cut history silently; the e2e note that such a hole heals itself was wrong.
Done: the cache also needs no two consecutive candles more than 2 days apart (crypto) or 7 calendar days (stocks: Easter and Christmas pass); a hole falls through to the download (still at most once per source, symbol and UTC day). After the last read every remaining hole is a warning `Mancano candele di {symbol} dal {a} al {b}: risultati non affidabili`. When the ccxt adapter hits `MaxCandlePages` it logs it and returns a `TruncatedCandles` list (it passes through the paper adapter unchanged), which the loader turns into the warning `Storico di {symbol} da {source} incompleto: …`. `docs/verification/e2e-nerv.md` (Punti aperti 1) is corrected.
Tests: ApiRulingsTests `BacktestOverACacheWithAHole_Downloads_AndWarnsWhenTheHoleStays`, `TruncatedHistory_Warned`, `StockBacktest_AcrossEaster_NoFalseHole`; `CcxtExchangeAdapterTests.DailyCandles_PageCapHit_ReturnedAsTruncated`.

## Final review — failed notifications are retried (F25, pinned test extended)
Plan: each queued text was sent once; when every channel failed it was only left "not suppressed".
Reality: the restart notice queued at boot, the one stale-data alert of an internet outage and halt or REALE fill alerts during a Telegram outage were lost (spec 7, anti-goal 4); `BotRunner.StopAsync` never flushed the queue.
Done: `NotificationHub` keeps a failed text per failed channel and sends it again to that channel only, after 30 s, then doubling up to 15 minutes, for at most 24 hours (then one log line). A channel that delivers the same text meanwhile clears its retry; a delivered retry starts the 10-minute dedupe like a normal send. `RunAsync` checks the retries every 5 s; `RetryDueAsync` and `PendingRetries` are public (tests use the fake clock). `BotRunner.StopAsync` flushes the queue and the due retries, bounded to 5 s, before marking the clean shutdown. Pending retries are kept in memory only (the fix list made persistence optional).
The pinned `NotificationHubTests.StalledChannel_DoesNotBlockOthers_AndFailedTextIsNotSuppressed` is extended: the delivered text is not retried, the stalled channel's copy is pending. New `FailedTwiceThenDelivered_OnceAfterTheBackoff`, `TwoChannels_OnlyTheFailedOneIsRetried_GivesUpAfter24Hours`, `BotRunnerTests.GracefulStop_FlushesTheQueuedNotifications`.

## Final review — symbols no longer refreshed are forgotten (F26)
Plan: the hub re-evaluated every symbol it had ever seen.
Reality: a symbol removed from the watchlist (or a closed position) went stale two minutes later and sent a false "Dati non aggiornati … Nessun ordine" to Telegram.
Done: `MarketDataHub.Retain(market, tracked)` silently removes that market's entries not tracked (no alert, no event). `MarketRefresher` calls it before `EvaluateStaleness` with the sets it refreshes: crypto = watchlist + the current account's positions (+ the live positions while in SIMULAZIONE, for F12's live sync); stocks = watchlist + stock positions.
Tests: `MarketDataHubTests.Retain_ForgetsUntrackedSymbolsSilently_TrackedOnesStillAlert`, `BotRunnerTests.MarketRefresher_SymbolDroppedFromTheWatchlist_NoFalseStaleAlert`.

## Final review — the watchdog no longer trusts a queued task run (F27)
Plan: `if (_task.TryRun()) … else StartProcess();`, where TryRun is true as soon as Windows queues an instance.
Reality: with a stale stored password (0x8007052E after a Windows password change) the task fell back to Ready and the policy ran it again on every backoff step, forever, with no fallback and no Problem; a task Running with /api/health failing returned None forever; Impostazioni showed "pronta".
Done: `SupervisorPolicy` counts StartTask decisions not followed by health: after 2 of them, or 60 s with the task back at Ready, it returns StartProcess for the rest of the outage and raises once `L'attività pianificata non riesce ad avviare il motore (password di Windows cambiata?): riesegui install.ps1. Il motore è stato avviato dall'app.` A task Running while health fails for 3 minutes raises once `Il motore non risponde da {n} minuti`. The policy stays IO-free (`TakeProblem()`); `EngineSupervisor` shows the problem as a balloon and logs it, and a `Process.Start` that throws is a problem once per outage. `/api/settings/autostart` carries `lastResult` (hex, null when never run) and Impostazioni shows a failed last run (0x8007052E names the password). README, Installazione: `Se cambi la password di Windows, riesegui install.ps1`.
Tests: SupervisorPolicyTests `TaskBackAtReady_AfterTwoRuns_ThirdActionStartsTheProcess_OneProblem`, `TaskRunning_EngineSilentForThreeMinutes_OneProblem`; `ApiRulingsTests.AutostartMapping_LastResultInHex`; `views.test.mjs`.

## Final review — "Avvia bot" from the tray in REALE (F28)
Plan: the tray posted `/api/bot/start` with no mode check, also when the status was unknown.
Reality: one click next to "Ferma bot" started REALE trading without the confirmation the app asks for.
Done: `TrayText.StartDecisionFor(status)`: unknown status → the balloon `Stato del motore non disponibile, riprova` and nothing is sent; REALE → `MessageBox` "Avviare il bot in modalità REALE? Invierà ordini veri sull'exchange." (Yes/No, warning, No by default) and the post only on Yes. The item reads `Avvia bot (REALE)` in REALE (`TrayText.StartLabel`).
Not done (optional in the fix list): a server-side `{ confirm: true }` on `/api/bot/start` in REALE, which would change the pinned `ApiRulingsTests` flow that starts REALE without a body.
Test: `TrayTextTests.StartFromTheTray_UnknownStatusRefused_RealeAsksFirst_LabelSaysReale`.

## Final review — failed upgrades restore autostart and the engine (F29)
Plan: `$oldTaskDisabled` was set from Stop-BotMercati's return value; `finally` only enabled the old task again.
Reality: a Ctrl+C or an error during the 20 s Wait-Process left the task disabled for good; after a robocopy failure the re-enabled task's 5-minute repetition booted a half-mirrored app; after a failure following a complete copy (e.g. 3 refused passwords) the engine stayed stopped until the next boot, silently.
Done (both scripts, same Stop-BotMercati text): `$script:oldTaskDisabled = $true` right after `Disable-ScheduledTask` (the return value stays). install.ps1 sets `$copyStarted = $true` just before robocopy and `$copyDone = $true` after it succeeds. In `finally`, with the old task disabled and nothing registered: a copy that stopped half-way leaves the task disabled with the warning `Copia non completata: l'avvio automatico resta disattivato per non avviare un programma copiato a metà. Chiudi i programmi che usano i file in <App> e riesegui install.ps1.`; otherwise `Enable-ScheduledTask` then `Start-ScheduledTask` and `Il motore precedente è stato riavviato; riapri Bot Mercati.` The BOM is kept (P61); `-WhatIf` still prints exactly 7 lines per script (P70), checked by running both with `-WhatIf` only.
Test: `DeliveryFilesTests.FailedUpgrade_TaskStateAndEngineAreRestored`.

## Final review — minors: risk and trading (M1–M11)
Plan: the fix list's "Fix now" minors M1–M11 (core, trading, tax texts).
Reality and Done:
- M1: the `IsProtective` summary now says "Ordini protettivi: saltano ogni limite tranne dati vecchi, orologio sfasato e quotazione non valida (C04)." No behaviour change.
- M2: an Entry buy is clamped to `BudgetEur × Risk.MaxPositionWeight − current value` before sizing (CryptoBot.TryPlaceAsync and StockAdvisor.BuildSuggestion); a tighter risk weight now gives a smaller entry, not a refusal. The tests use a 3 % risk weight, not the 5 % the list suggests, because 5 % of the test budget equals the 500 € order cap and could not tell the two limits apart.
- M3: `StrategyFactory.HistoryDays(cfg, market)` = max(400, ceil(max(SmaLong + 1, momentum lookback + 1) × (stocks 365/252, crypto 1)) + 30) days; used by the crypto daily fetch and by the stock fetch and stored read. A long SMA on stocks no longer starves the strategy.
- M4: the backtester does not count StopExit/EmergencyStop trades in the day's order count; the buy-and-hold series is labelled "Compra e tieni (senza tasse)"; the trend strategy adds the warning "Prese di profitto valutate solo sulla chiusura giornaliera". Whole shares and the minimum stock fee (`StockWholeShares`, `StockFeeMinEur` on BacktestConfig) are opt-in, default off, and the engine's /api/backtest turns them on for stocks; the default stays off so the pinned Backtester cases keep their fractional quantities.
- M5: TaxLedger's three ArgumentException messages are in Italian.
- M6: a STOP issued while a sale is cancelling the emergency stop places no TakeProfit (`if (!_state.Running) return false;`).
- M7: a halt cancels the open buys of every non-protective purpose (Entry, Pac, Rebalance). Unconfirmed cancels are retried each cycle while halted, each confirmed one journaled once as "Blocco: annullato l'ordine {id} confermato in ritardo"; the halt message ends "; annullamenti non confermati: N, ritentati a ogni ciclo."
- M8: when the halt check is skipped because a position has no fresh quote, one `alert` per account and Rome day: "Limiti di perdita giornaliera e drawdown sospesi: manca un prezzo aggiornato per {symbols}". It names only the symbols without a fresh quote (an invalid quote already has its own per-episode alert).
- M9: `CryptoBot.UnhaltAsync` runs the unhalt inside the cycle gate; `/api/bot/unhalt` awaits it.
- M10: replacing the API keys while REALE is active stops the bot ("chiavi") and invalidates the reconciler (next start runs a full reconcile); `/api/bot/start` in REALE answers 409 `connection_test_required` "Esegui il test della connessione prima di avviare in REALE" until a connection test succeeds.
- M11: `CryptoBot.StopSafelyAsync(source)` never throws; an unreachable exchange is journaled "STOP da {source}: bot fermato, ordini aperti non verificati ({msg})" (was "non annullati"). The API and Telegram use it; Telegram replies "STOP eseguito: bot fermato; ordini aperti non verificati: {msg}".
Tests: `CryptoBotFinalReviewTests` (StopDuringTheSalesStopCancel_…, Halt_CancelsOpenBuys_…, HaltCheckSkipped_…, StopSafely_RealeWithoutKeys_…, RiskWeight3Pct_…), `StockAdvisorFinalReviewTests` (RiskWeight3Pct_EntrySuggestionSizedToIt, SmaLong350_OnStocks_…), `BacktesterTests` (Stocks_WholeSharesAndMinimumFee_WhenAsked, StopExits_DoNotUseUpTheDaysOrders), `TaxLedgerTests.Errors_AreInItalian`, `ApiFinalReviewTests.KeysReplacedInReale_…`.

## Final review — minors: engine platform and security (M12–M19)
Plan: the platform and security minors.
Reality and Done:
- M12: `/api/notify/test` runs the Telegram and email tests together; the email test uses a 25 s timeout (real sends keep 60 s), so the port-465 hint arrives before the UI gives up.
- M13: `EngineMain.RunAsync` catches start-up failures, appends one scrubbed line to `<Logs>\engine-yyyyMMdd.log` and returns distinct exit codes (3 port in use, said only for Kestrel's AddressInUseException; 4 database, with a hint naming the newest backup for a corrupt or non-SQLite file; 5 other).
- M14: the journal scrubs the current secret values from the message and the data; `OrderAck.Error` is scrubbed before it is stored.
- M15: each SSE client records its LAN session; `LanAuth.RevokeAll` ends the LAN streams (loopback streams stay), and the ping re-checks the session.
- M16: an empty `passwordHash` counts as no password everywhere (LAN not bound, host check, LAN login).
- M17: the self-test reports an unreadable secrets file as a warning, without printing any value.
- M18: forwarded headers are disabled in the host configuration, and the page token is given only on the loopback listener.
- M19: the journal CSV guard also escapes a leading tab and carriage return.
Tests: `NotificationHubTests.EmailTest_HangingServer_…`, `EngineHostTests` (CorruptDatabase_LogLineWritten_DistinctExitCode, EmptyPasswordHash_LanNotBound), `SelfTestTests.UnreadableSecrets_Warned_NoValuePrinted`, `ApiFinalReviewTests` (Journal_ScrubsSecretsFromMessageAndData, RevokeAll_EndsTheLanStream_…, Token_OnlyOnTheLoopbackListener_…, JournalCsv_LeadingTabAndCarriageReturn_AreEscaped).

## Final review — minors: web UI (M21–M25)
Plan: the UI minors.
Reality and Done:
- M21: a STOP that times out reads the status; with the bot stopped the toast says "Bot fermato; annullamento degli ordini in corso" instead of "STOP non inviato".
- M22: positions carry `stale` and `asOf` from the quote and stale rows are dimmed; in Azioni only pending suggestions are dimmed when their data is old.
- M23: prices below 1 show 4 significant digits, up to 8 decimals (0,00001234 €).
- M24: done separately, see "Final review — M24 wording".
- M25: the SSE reconnect also refreshes the status.
Tests: `tests/ui/format.test.mjs` (M23), `tests/ui/api.test.mjs` (M21 `stopFailureText`), `ApiFinalReviewTests.Positions_StaleAndAsOf_FromTheQuote` (M22).

## Final review — minors: desktop and delivery (M26–M31)
Plan: the desktop and delivery minors.
Reality and Done:
- M26: the desktop asks the engine it started to shut down every second until it accepts, the process exits or 20 s pass; only then Kill (`EngineSupervisor.RequestShutdownAsync`).
- M27: only a missing WebView2 runtime makes the browser permanent. Any other WebView2 failure opens the browser once with "Finestra non disponibile: interfaccia aperta nel browser", and the next "Apri" tries the window again (`TrayText.WindowFallback`).
- M28: every `-TaskName` call in install.ps1 and uninstall.ps1 also passes `-TaskPath '\'` (piped Disable/Enable act on the task object already found).
- M29: README: Git in Requisiti, the exact `cd` line before build.ps1, the full `-WhatIf` command, an update asks for the Windows password again and the app must be reopened, how to restart the task-owned engine after an Accesso da rete change, the hidden tray icons (^). The password-change note came with F27.
- M30: uninstall.ps1's "Scrivi SI" text warns that in REALE the open positions and emergency stops stay on the exchange unwatched. The BOM is kept; both scripts still print exactly 7 `WhatIf:` lines (run with `-WhatIf` only).
- M31: DeliveryFilesTests pins the repetition, the 30 s delay, priority 5, the read/execute ACE, the task path, and the order Stop-Process → Disable-ScheduledTask → /api/engine/shutdown inside Stop-BotMercati in both scripts.
Tests: `ShutdownRetryTests` (3), `WindowFallbackTests`, `DeliveryFilesTests.Scripts_FinalReviewPins`.

## Final review — M24 wording (pinned assertion updated by controller ruling)
Plan: the HUD alert read "{n} ordini azioni da confermare" for every n.
Reality: with one pending order it read "1 ordini azioni da confermare".
Done: `EndpointsBot` writes "1 ordine azioni da confermare" for one and keeps "{n} ordini azioni da confermare" otherwise. The pinned assertion in `ApiRulingsTests.Hud_SparkChangeAlertsFearGreed_AndStockTotalsNullWithoutAValue` now expects the singular; this pinned-test change was approved by the controller.
Test: `ApiRulingsTests.Hud_SparkChangeAlertsFearGreed_AndStockTotalsNullWithoutAValue`.

## Final review — daily loop: a summary failure behind a failing backup is logged
Plan: `DailyOnceAsync` runs the backup and the summary independently and rethrows the first failure, which RunGuardedAsync alerts.
Reality: when both failed in the same cycle, the summary's exception was dropped without a trace (`first ??= e`). This came up while investigating `BotRunnerTests.DailyLoop_FailingBackup_DoesNotBlockTheSummary`, which failed once in a full run and never again in 30 runs alone and 16 full runs. That test is single-threaded on a fake clock, with no delays or waits. The only things that could fail without a message are the two errors the runner keeps running past: the alert's journal write and a summary failure behind the failing backup.
Done: the second failure is logged as a warning, "Riepilogo giornaliero non inviato", with its exception; the backup's failure is still the one thrown and alerted. The test now captures the runner's log and first asserts that the only line is the expected backup warning, so a recurrence names its cause. No retry and no longer wait were added.
Tests: `BotRunnerTests.DailyLoop_BackupAndSummaryBothFail_SummaryFailureLogged` (red before the change); `DailyLoop_FailingBackup_DoesNotBlockTheSummary` gained the log assertion, and its existing assertions are unchanged.

## Final review residual — assigned coins added to a bot-bought position (R1)
Plan: F1 measures assigned holdings from the hand-over price.
Reality: adding assigned coins to an existing REALE position blended their tax cost into AverageEntryPrice while ExitReference stayed null. A bot-bought trend position (distance > 0, so GiveStop never runs) then had the blended tax cost as its exit anchor. A high cost sold everything with a StopExit; a cost of 0 fired the take-profits at once.
Done: `PlanHoldingChanges` sets `ExitReference = pos.ExitReference ?? pos.AverageEntryPrice` (the pre-blend anchor) when it increases a position, so the existing stops stay where they were; the blend stays in AverageEntryPrice for the cost.
Test: `CryptoBotTests.BotBoughtTrendPosition_PlusAssignedHolding_NoStopExitNoTakeProfit` (cost 90 000 and cost 0).

## Final review residual — CSV hint in euro (R2)
Plan: M20 asked the CSV hint to say the prices are in euro.
Reality: the hint read "Prezzo medio" with no €, and the M20 entry wrongly said it already did.
Done: `CSV_HINT` (azioni.js) reads "Formato: Simbolo;Quantità;Prezzo medio (€);Data;Commissioni (€). Data e Commissioni sono facoltative; i prezzi in dollari vanno convertiti in euro prima dell'importazione. …"; the M20 entry is corrected.
Test: `tests/ui/azioni.test.mjs` (residual R2).

## Final review residual — REALE positions refreshed while in SIMULAZIONE (R3)
Plan: F26 keeps in the hub only the symbols that are refreshed.
Reality: the kept set included the REALE positions while in SIMULAZIONE, but nothing refreshed them. A REALE position off the watchlist turned stale about 120 s after the switch and raised "Dati non aggiornati per …" on Telegram.
Done: the quote refresh and the kept set are one list (`TrackedCrypto`): the watchlist, the current account's positions and, in SIMULAZIONE, the REALE positions. They are quoted through the SIMULAZIONE adapter's public quotes, which also keeps the tax summary's REALE value fresh.
Test: `BotRunnerTests.MarketRefresher_LiveOnlySymbol_AfterSwitchToPaper_StillRefreshed_NoFalseStaleAlert`.

## Final review residual — stock exits on a day without fresh history (R4)
Plan: F4 postpones the daily decision when the stored history ends with an earlier day's partial bar.
Reality: the `continue` also skipped the quote-based exits. On a day when the refetch failed, a managed trend position got no stop or take-profit suggestion; a csv/manual holding switched to managed has no broker stop, so it had no protection.
Done: with a stale set the decision line is still journaled once a day, and a held trend position (configured or owner "trend") is still evaluated with `ExitRules.Evaluate(state, quote, NaN, trend, symbol)`. A stop or take-profit becomes a suggestion as usual; the candle-based decisions still wait.
Test: `StockAdvisorTests.Refetch_ReturnsNothing_QuoteBelowTheStop_OneStopExitSuggestion`.

## Final review residual — a corrected sale takes the same lots (R5)
Plan: F21 corrects an executed sale by putting back what it took and selling again.
Reality: the lots were put back with a new id (or merged into another same-day lot), so a LIFO sale corrected for its price alone could take a different lot. In the example, the cost went from 2 000 € to 1 000 €.
Done: the sale record (kv `stock.sale:{id}`) also keeps the lots before and after the sale, in order. A correction restores the lots exactly as the sale found them when the lots have not changed since. Otherwise it is refused with 422 "dopo questa vendita la posizione è cambiata: correggi la posizione con Modifica e Registra vendita", like a corrected buy after a later sale.
Test: `StockAdvisorTests.CorrectedSell_PriceOnly_TwoSameDayLots_LifoCostUnchanged`.

## Final review residual — stock halt references on manual portfolio changes (R6)
Plan: F8 treats budget and assigned-holding changes as deposits for the halts; F23 applied it to the stock budget only.
Reality: turning "Gestita dal bot" on or off, deleting a managed holding, or editing its quantity or cost moved the stock equity by the holding's unrealized result. The next cycle could halt with a false daily loss or drawdown.
Done: under the advisor gate, `SetManagedByBotAsync`, `DeleteHoldingAsync`, `EditHoldingAsync` and `AddHoldingAsync` (a managed add) shift `bot.peak:stocks` and today's `bot.daystart:stocks` by the change of the holding's contribution. The contribution is valued at the fresh quote and FX, and the shift is journaled as `config`: "Azioni: riferimenti dei limiti di perdita spostati come un versamento o un prelievo: …". When the value is not known, both references restart from the next complete reading.
Tests: `StockAdvisorTests.HoldingHandedOver_UnrealizedLoss10PctOfTheBudget_NoHalt`, `StockAdvisorTests.ManagedHoldingEditedOrRemoved_NoHalt`.

## Final review residual — notification retries never hold up a working channel (R7)
Plan: F25 retries a failed text on the channel that failed.
Reality: every due retry was sent one after another, on the loop that drains the queue. A stalled channel cost its full timeout per retry, so a halt alert queued meanwhile waited for the whole pass (minutes) before reaching the working channel.
Done: the due retries are grouped by channel and the channels run side by side. After a channel's first failure in a pass, its other due retries move to their next backoff without being sent. A pass therefore lasts at most one channel timeout.
Test: `NotificationHubTests.HangingChannelWithManyDueRetries_NewTextReachesTheGoodChannelWithinAboutOneTimeout` (2,47 s before, under 1,5 s after).

## Final review residual 2 — the R1 anchor only for a position that already has its stop
Plan: R1 keeps the pre-blend anchor when assigned coins are added to a position.
Reality: an assigned-only holding increased before its first REALE cycle (distance 0, no ExitReference yet) got its first tax cost as the anchor. GiveStop then kept it: with cost 0 the take-profits fired at once, with cost 90 000 a StopExit sold everything, and the halt base valued the coins at that cost.
Done: `PlanHoldingChanges` sets `ExitReference = pos.ExitReference ?? pos.AverageEntryPrice` only when `InitialStopDistance > 0`. Otherwise ExitReference stays null, so GiveStop anchors at Last and the halt base uses the hand-over value.
Test: `CryptoBotTests.AssignedOnlyHolding_IncreasedBeforeItsFirstStop_AnchoredAtLast_NoExits_HaltBaseAtHandOver` (cost 0 and 90 000).

## Final review residual 2 — a stock holding without a price is valued at its cost for the halt references
Plan: R6 shifted the stock halt references by the holding's value, and forgot them when it could not be valued.
Reality: a missing quote or FX rate erased the drawdown peak and today's day start without a journal line. The reference shift also used the request's token, so a client abort during an FX download could skip it after the change was committed.
Done: a holding that cannot be valued counts at its unit cost (contribution 0, like crypto F8's HandOverPrice fallback). This is journaled once per change as `config` "Azioni: {symbol} senza prezzo aggiornato o cambio: valutata al costo per i limiti di perdita", and the references are kept. The shift runs with `CancellationToken.None`. The R6 entry's "references restart" sentence is superseded by this one.
Test: `StockAdvisorTests.ManagedAdd_WithoutAQuote_ValuedAtCost_ReferencesKept_OneLine`.

## Final review residual 2 — sale records from before R5 cannot be corrected
Plan: R5 restores the lots kept in the sale record.
Reality: a `stock.sale:{id}` record written before R5 has no `LotsBefore`/`LotsAfter`, so its correction is refused with the "posizione è cambiata" message even when nothing changed. None exist: the app was never installed on NERV.
Done: no code change; such a sale is fixed with Modifica and Registra vendita.

## Final review residual 2 — parked: halt base of a merged crypto position
The halt base values the assigned coins of a merged position (bot-bought plus assigned, R1) at the bot's pre-blend entry price rather than at the hand-over price, so the limits can be somewhat tighter or looser than intended. Parked by the reviewer as minor.

## Task 29 — Account Windows senza password (installazione su NERV)
Plan: the "BotMercati Engine" task runs at boot without logon, registered with the user's stored Windows password.
Reality: NERV's Windows account has no password. Windows refuses a stored blank password for a background (batch) logon, so the plan's registration cannot succeed there.
Done: install.ps1 accepts an empty password in the credential prompt. It then registers the same task with an Interactive principal and an AtLogOn trigger for that user, keeping the same 30 s delay, 5-minute repetition and settings. On an account without a password, Windows signs in automatically at boot, so the engine still starts with the PC. It runs in the user's session, not session 0, and keeps the same DPAPI keys and %LOCALAPPDATA%. An account with a password keeps the boot-without-logon task.

## Richiesta utente 2026-12-01 — Interruttore SIMULAZIONE/REALE, colori per modalità, niente STOP nella barra laterale
Plan: spec 13 has a red STOP always visible at the bottom of the rail, plus a mode pill (SIMULAZIONE amber / REALE red) that opens Crypto. The watermark shows only in SIMULAZIONE.
Reality: after installing, the user asked for these changes in the UI (explicit user decision, not a plan defect).
Done:
- The rail STOP button is gone. The only STOP in the page is the topbar toggle: "Avvia bot" becomes "Stop bot", which runs the same STOP flow (confirm; cancels open entry and take-profit orders; emergency stops stay). The tray menu "Ferma bot" is unchanged.
- The mode pill is now a switch: SIMULAZIONE | REALE. It never activates REALE by itself. Towards REALE it opens the Crypto view, where the requirements and the protected activation are (password + ATTIVA). Towards SIMULAZIONE it asks first, then posts mode=paper.
- The watermark shows in both modes ("SIMULAZIONE" / "REALE") in the mode colour.
- The accent colour follows the mode: orange (#f97316) in SIMULAZIONE and purple (#8b5cf6) in REALE. It colours primary buttons, the active view, tabs, focus, inputs, button hover edges and checkboxes.

## Task 29 — Finestra della console del motore (account senza password)
Plan: the task runs the console engine in session 0 (a stored-password task), so no window appears.
Reality: on NERV the task uses an interactive logon, so Windows gave the engine its own visible console window. Closing that window ended the engine with 0xC000013A. Nothing restarted it until the next sign-in: the 5-minute repetition of a logon trigger only begins at sign-in.
Done: with `--headless`, the engine releases a console that only it uses (`FreeConsole`; output then goes to `TextWriter.Null`, and the file log is unchanged). The window closes by itself right after start. A console shared with a terminal, when the engine is started by hand, is left alone. Test: `EngineOptionsTests.HeadlessConsole_DetachesOnlyAnOwnConsole`.

## Richiesta utente 2026-12-01 — Cartella di installazione a scelta (install.ps1 -Root)
Plan: Bot Mercati is installed in `%LOCALAPPDATA%\BotMercati` (`app\`, `data\`, `webview2\`); the home is `BOTMERCATI_HOME` or that folder.
Reality: the user wants the whole folder somewhere of their choice, for example on the Desktop. A persistent `BOTMERCATI_HOME` user variable is not acceptable: `dotnet test` and dev runs would inherit it and touch the real data.
Done:
- `AppPaths.ResolveHome` (engine) and `DesktopPaths.ResolveHome` (desktop) got a pure overload with the env value, localAppData, baseDirectory and a `fileExists` function. Order: `BOTMERCATI_HOME`; else the parent of the exe folder when that folder is named `app` (any case) and the parent holds `BotMercati.home`; else `%LOCALAPPDATA%\BotMercati`. The 2-argument overload is unchanged. Tests: `Home_ResolutionOrder_EnvThenMarkerNextToApp_ThenLocalAppData` (engine and desktop).
- `install.ps1 -Root <folder>`. Omitted: the folder of the registered task (`<X>\app\BotMercati.Engine.exe`), else `%LOCALAPPDATA%\BotMercati`. It writes `<Root>\BotMercati.home` before the copy. When the previous folder differs, it moves `data\` and `webview2\` (only if `<Root>\data` does not exist; else it warns and keeps both), then deletes the previous `app\`, its marker and the previous folder if empty. Every step goes through ShouldProcess, so `-WhatIf` lists them. The consent text mentions the move.
- Order: the move and the deletion of the previous program run after the new copy and the new task succeeded (not right after the stop), so a failed install leaves the old data and the old program usable and the re-enabled old task still works.
- `uninstall.ps1` finds the folder from its own location (`<Root>\app` with the marker), else from the task, else `%LOCALAPPDATA%\BotMercati`, and removes the marker with the program.
- README: the hard-coded `%LOCALAPPDATA%\BotMercati` paths became "la cartella di Bot Mercati" where it matters.
