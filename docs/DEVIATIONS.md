# Deviations from the plan

## Task 6 — daily loss on budget (ruling)
Plan: `CheckHaltConditions` halts when `EquityEur <= DayStartEquityEur × (1 − DailyLossLimit)`.
Reality: spec 17.1 and the Global Constraints measure the 3 % daily loss on the market's bot budget, not on day-start equity.
Done: the rule is `DayStartEquityEur > 0 && EquityEur <= DayStartEquityEur - BudgetEur * DailyLossLimit` (ruling R-A1C1). Rule order unchanged; pinned test values (9700 triggers, 9701 does not) are unaffected.

## Task 7 — SMA200 half sale on the crossing day (ruling P03)
Plan: the held-position branch passed the SMA to `ExitRules.Evaluate` only on the crossing day, so the rule re-tested `Quote.Last < SMA`.
Reality: a live bounce above the SMA before evaluation would lose the exit for good, while backtests (Last = close) always fire it.
Done: `TrendAtrStrategy` calls `ExitRules.Evaluate` with NaN SMA (stops and take-profit only); if none fires and `crossed && BelowSmaSellFraction > 0` it returns the half sale without re-testing `Quote.Last`. `ExitRules` rule 4 unchanged. Extra test `BelowSma_CrossingDay_DoesNotRetestLivePrice` added.
