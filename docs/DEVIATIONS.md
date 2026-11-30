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
