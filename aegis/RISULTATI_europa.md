# AEGIS - risultati della calibrazione

Generato il 2026-12-02 13:41 con 2000 prove per fold. Capitale 10000, costi e tasse italiane inclusi.

## Walk-forward out-of-sample (2013-06-14 -> 2026-11-30)

Per ogni finestra di test i parametri sono stati scelti solo con i dati precedenti.

```
                           AEGIS calibrato  Param. default         EXSA.DE
Rendimento totale                 +308.76%        +169.11%        +188.61%
CAGR (annuo composto)              +11.03%          +7.63%          +8.19%
Volatilita' annua                    17.0%           17.4%           16.0%
Sharpe                                0.70            0.51            0.57
Sortino                               0.96            0.68            0.78
Max drawdown                       -29.14%         -24.90%         -35.75%
Calmar                                0.38            0.31            0.23
Anni positivi                        64.3%           64.3%           78.6%
Anno peggiore                      -19.53%         -11.84%         -11.60%
Anno migliore                      +45.23%         +25.49%         +27.40%
```

AEGIS e' gia' al netto di commissioni e tasse; il benchmark buy & hold e' al lordo. CAGR del benchmark venduto alla fine e tassato al 26%: +7.09%

| Test | AEGIS | Benchmark | Default | Max DD | Titoli | Ribil. | Stop ATR | Target vol |
|---|---|---|---|---|---|---|---|---|
| 2013-06-14 -> 2015-06-16 | +27.08% | +37.09% | +13.82% | -16.89% | 4 | 63 | 0.0 | 0.00 |
| 2015-06-17 -> 2017-06-08 | +12.00% | +5.43% | +31.28% | -21.69% | 11 | 63 | 0.0 | 0.12 |
| 2017-06-09 -> 2019-06-05 | +14.38% | +0.33% | +7.03% | -25.59% | 5 | 63 | 0.0 | 0.21 |
| 2019-06-06 -> 2021-06-04 | +33.75% | +25.34% | +11.88% | -19.33% | 6 | 42 | 0.0 | 0.22 |
| 2021-06-07 -> 2023-05-23 | -8.36% | +7.12% | +6.29% | -29.14% | 9 | 63 | 0.0 | 0.00 |
| 2023-05-24 -> 2025-05-16 | +80.47% | +22.96% | +37.23% | -21.17% | 10 | 42 | 0.0 | 0.36 |
| 2025-05-19 -> 2026-11-30 | +13.50% | +20.11% | +3.10% | -15.54% | 9 | 63 | 0.0 | 0.32 |

## Monte Carlo su rendimenti out-of-sample (1 anno, 5000 percorsi)

- Rendimento: P5 -16.21% / mediana +11.32% / P95 +44.44%
- Probabilita' di chiudere l'anno in perdita: 26.0%
- Drawdown nell'anno: mediano -13.55%, peggiore 5% -27.61%

## Parametri finali (calibrati su tutto lo storico, obiettivo 0.1225)

Performance in-sample (ottimistica per costruzione, usare il walk-forward come stima):

```
                                     AEGIS         EXSA.DE
Rendimento totale                 +318.33%        +311.01%
CAGR (annuo composto)               +8.56%          +8.45%
Volatilita' annua                    14.3%           16.5%
Sharpe                                0.64            0.57
Sortino                               0.89            0.79
Max drawdown                       -33.63%         -35.75%
Calmar                                0.25            0.24
Anni positivi                        72.2%           77.8%
Anno peggiore                      -22.11%         -11.60%
Anno migliore                      +25.54%         +27.40%
```

```toml
top_n = 11
rebalance_days = 42
hold_buffer = 3.926536876495073
w_mom_12_1 = 0.8677121364919278
w_mom_6 = 0.22478672746423878
w_mom_3 = 0.2925810949517673
w_rev_1m = 0.1375145852875972
w_quality = 0.7121194385871885
w_low_vol = 0.03490112665692746
w_model = 0.6208561470317755
w_ind = 0.0
w_high = 0.0
trend_filter = false
min_score = -0.42651010503077624
vol_power = 1.1447283831124595
score_power = 1.2607453829909665
max_weight = 0.11331743318176067
target_vol = 0.1910909900595949
max_exposure = 1.0
use_regime = false
exp_neutral = 0.9013885774309478
exp_risk_off = 0.5699626848332402
exp_crisis = 0.4997458406067121
regime_trigger = true
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = true
safe_haven_max = 0.5400087160488918
regime_slow = true
core_fill = 0.0
core_weight = 0.0
resize_held = false
tax_hold = 0.0
cluster_corr = 0.6717095107483296
cluster_cap_base = 0.6383535036440646
cluster_cap_mom = 1.9224818151800886
cluster_cap_sent = 0.40921069629133155
min_confirm = 0
conv_k = 1.142140548896691
cat_stop = 0.0
lock_trigger = 0.0
lock_trail = 0.38239643090048525
dd_daily = true
pyr_trigger = 0.0
pyr_boost = 0.28752128178700403
harvest_loss = 0.0
eq_curve_ma = 0
eq_curve_cut = 0.3680531456159191
fast_entry = false
fast_breakout = 55
fast_relvol = 1.481970949355183
fast_w = 0.1832497441458671
fast_max = 1
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.5
min_trade_frac = 0.06724162369742766
```

Membro ensemble 2:
```toml
top_n = 12
rebalance_days = 63
hold_buffer = 3.0016256769810665
w_mom_12_1 = 1.1792216601659442
w_mom_6 = 0.3831704580443487
w_mom_3 = 0.8745509498921789
w_rev_1m = -0.25792954813960056
w_quality = 0.05285005950993016
w_low_vol = 0.26061877144562673
w_model = 0.27978174836996317
w_ind = 0.0
w_high = 0.0
trend_filter = true
min_score = -0.4716861982027325
vol_power = 0.2107520978816435
score_power = 0.0009672628014575357
max_weight = 0.2891147863802801
target_vol = 0.2872669725427138
max_exposure = 1.0
use_regime = true
exp_neutral = 0.7047510757185805
exp_risk_off = 0.22103986513238585
exp_crisis = 0.22103986513238585
regime_trigger = false
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = true
safe_haven_max = 0.7046790851902693
regime_slow = true
core_fill = 0.0
core_weight = 0.0
resize_held = true
tax_hold = 0.30810171560984567
cluster_corr = 0.7
cluster_cap_base = 0.4
cluster_cap_mom = 0.8
cluster_cap_sent = 0.5
min_confirm = 0
conv_k = 0.0
cat_stop = 0.0
lock_trigger = 0.0
lock_trail = 0.25
dd_daily = false
pyr_trigger = 0.0
pyr_boost = 0.5
harvest_loss = 0.0
eq_curve_ma = 0
eq_curve_cut = 0.6
fast_entry = false
fast_breakout = 55
fast_relvol = 1.3
fast_w = 0.1
fast_max = 2
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.5
min_trade_frac = 0.022648302681287216
```

Membro ensemble 3:
```toml
top_n = 6
rebalance_days = 63
hold_buffer = 2.802605836972223
w_mom_12_1 = 1.0634967520730114
w_mom_6 = 1.0385256999211898
w_mom_3 = 0.6622195742354982
w_rev_1m = -0.38875317440105955
w_quality = 0.6907783847085822
w_low_vol = 0.6177898580829146
w_model = 0.37755199385795946
w_ind = 0.0
w_high = 0.0
trend_filter = true
min_score = -0.22508470520358914
vol_power = 1.4209521635877995
score_power = 0.8752038443633572
max_weight = 0.39765331197193
target_vol = 0.0
max_exposure = 1.0
use_regime = false
exp_neutral = 0.6836997609306983
exp_risk_off = 0.23529721902438344
exp_crisis = 0.23529721902438344
regime_trigger = true
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = false
safe_haven_max = 0.492911458353769
regime_slow = true
core_fill = 0.7120650481294544
core_weight = 0.0
resize_held = false
tax_hold = 0.0
cluster_corr = 0.7
cluster_cap_base = 0.4
cluster_cap_mom = 0.8
cluster_cap_sent = 0.5
min_confirm = 0
conv_k = 0.0
cat_stop = 0.0
lock_trigger = 0.0
lock_trail = 0.25
dd_daily = false
pyr_trigger = 0.0
pyr_boost = 0.5
harvest_loss = 0.0
eq_curve_ma = 0
eq_curve_cut = 0.6
fast_entry = false
fast_breakout = 55
fast_relvol = 1.3
fast_w = 0.1
fast_max = 2
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.5
min_trade_frac = 0.0062987425106247885
```

Membro ensemble 4:
```toml
top_n = 7
rebalance_days = 15
hold_buffer = 3.348241651271733
w_mom_12_1 = 0.7611380483252645
w_mom_6 = 1.2585994086663792
w_mom_3 = 0.21349831631963956
w_rev_1m = 0.30290434124296084
w_quality = 0.14225833117119957
w_low_vol = -0.23810041097248563
w_model = 1.0310440462317518
w_ind = 0.0
w_high = 0.0
trend_filter = true
min_score = 0.2756068233954194
vol_power = 1.2464731672076654
score_power = 0.886121378974611
max_weight = 0.30050046364264793
target_vol = 0.0
max_exposure = 1.0
use_regime = false
exp_neutral = 0.6339315624719957
exp_risk_off = 0.3568282335395573
exp_crisis = 0.3568282335395573
regime_trigger = false
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = false
safe_haven_max = 0.7113199024925319
regime_slow = false
core_fill = 0.0
core_weight = 0.0
resize_held = true
tax_hold = 0.0
cluster_corr = 0.6465593550065962
cluster_cap_base = 0.4575502885061943
cluster_cap_mom = 1.064560360095848
cluster_cap_sent = 0.1358237306652177
min_confirm = 2
conv_k = 0.0
cat_stop = 0.41528910892486853
lock_trigger = 1.0829328545248216
lock_trail = 0.36273892877191816
dd_daily = false
pyr_trigger = 0.0
pyr_boost = 0.8987512376299223
harvest_loss = 0.0
eq_curve_ma = 0
eq_curve_cut = 0.7943614476051719
fast_entry = true
fast_breakout = 20
fast_relvol = 1.626879344301834
fast_w = 0.22539556538603756
fast_max = 3
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.5
min_trade_frac = 0.09000053172170988
```

Membro ensemble 5:
```toml
top_n = 5
rebalance_days = 63
hold_buffer = 2.5484620619530656
w_mom_12_1 = 1.005072523228415
w_mom_6 = 0.17144644454141655
w_mom_3 = 0.8404019439722066
w_rev_1m = -0.7925065554068834
w_quality = 0.6548095262928799
w_low_vol = -0.027480444709698293
w_model = 1.057879259793327
w_ind = 0.0
w_high = 0.0
trend_filter = true
min_score = 0.13521553364097327
vol_power = 0.7716146577485209
score_power = 0.9303827537246403
max_weight = 0.2672656706491437
target_vol = 0.0
max_exposure = 1.0
use_regime = false
exp_neutral = 0.895286245104866
exp_risk_off = 0.38963439824028206
exp_crisis = 0.0369686997290688
regime_trigger = true
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = false
safe_haven_max = 0.8306880807147259
regime_slow = true
core_fill = 0.0
core_weight = 0.0
resize_held = false
tax_hold = 0.0
cluster_corr = 0.7
cluster_cap_base = 0.4
cluster_cap_mom = 0.8
cluster_cap_sent = 0.5
min_confirm = 0
conv_k = 0.0
cat_stop = 0.0
lock_trigger = 0.0
lock_trail = 0.25
dd_daily = false
pyr_trigger = 0.0
pyr_boost = 0.5
harvest_loss = 0.0
eq_curve_ma = 0
eq_curve_cut = 0.6
fast_entry = false
fast_breakout = 55
fast_relvol = 1.3
fast_w = 0.1
fast_max = 2
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.5
min_trade_frac = 0.06935535606673167
```

Parametri salvati in C:\Users\david\AEGIS_calc\out\cal_eugrid_ens5_EU-ens5_1.toml | report in RISULTATI_cal_eugrid_ens5_EU-ens5_1.md | tempo 19s
