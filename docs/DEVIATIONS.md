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
