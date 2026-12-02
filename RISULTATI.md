# AEGIS - risultati della calibrazione

Generato il 2026-12-02 12:18 con 2000 prove per fold. Capitale 10000, costi e tasse italiane inclusi.

## Walk-forward out-of-sample (2009-01-05 -> 2026-11-30)

Per ogni finestra di test i parametri sono stati scelti solo con i dati precedenti.

```
                           AEGIS calibrato  Param. default             SPY
Rendimento totale                +2044.99%       +1143.04%        +898.92%
CAGR (annuo composto)              +18.68%         +15.12%         +13.72%
Volatilita' annua                    20.8%           19.4%           17.8%
Sharpe                                0.93            0.82            0.81
Sortino                               1.32            1.17            1.15
Max drawdown                       -25.57%         -24.07%         -33.82%
Calmar                                0.73            0.63            0.41
Anni positivi                        88.9%           77.8%           88.9%
Anno peggiore                      -15.05%         -17.23%         -18.52%
Anno migliore                      +79.37%         +60.13%         +31.62%
```

AEGIS e' gia' al netto di commissioni e tasse; il benchmark buy & hold e' al lordo. CAGR del benchmark venduto alla fine e tassato al 26%: +12.21%

| Test | AEGIS | Benchmark | Default | Max DD | Titoli | Ribil. | Stop ATR | Target vol |
|---|---|---|---|---|---|---|---|---|
| 2009-01-05 -> 2011-01-03 | +20.99% | +41.20% | +35.55% | -12.47% | 4 | 63 | 3.9 | 0.31 |
| 2011-01-04 -> 2013-01-04 | +13.67% | +18.91% | +15.68% | -12.23% | 6 | 63 | 0.0 | 0.37 |
| 2013-01-07 -> 2015-01-06 | +44.70% | +40.55% | +62.46% | -19.20% | 4 | 63 | 0.0 | 0.32 |
| 2015-01-07 -> 2017-01-05 | +82.70% | +16.85% | +70.81% | -16.01% | 3 | 15 | 0.0 | 0.39 |
| 2017-01-06 -> 2019-01-08 | +42.16% | +16.66% | +24.58% | -20.75% | 3 | 63 | 0.0 | 0.00 |
| 2019-01-09 -> 2021-01-07 | +111.96% | +51.77% | +62.30% | -19.76% | 5 | 21 | 0.0 | 0.19 |
| 2021-01-08 -> 2023-01-09 | -5.08% | +4.56% | -4.62% | -23.00% | 7 | 5 | 0.0 | 0.00 |
| 2023-01-10 -> 2025-01-13 | +83.31% | +53.02% | +63.34% | -18.80% | 11 | 21 | 0.0 | 0.38 |
| 2025-01-14 -> 2026-11-30 | +12.52% | +27.89% | -9.30% | -23.74% | 3 | 10 | 0.0 | 0.00 |

## Monte Carlo su rendimenti out-of-sample (1 anno, 5000 percorsi)

- Rendimento: P5 -13.62% / mediana +18.41% / P95 +64.53%
- Probabilita' di chiudere l'anno in perdita: 18.4%
- Drawdown nell'anno: mediano -15.35%, peggiore 5% -28.17%

## Parametri finali (calibrati su tutto lo storico, obiettivo 0.2076)

Performance in-sample (ottimistica per costruzione, usare il walk-forward come stima):

```
                                     AEGIS             SPY
Rendimento totale               +15364.48%       +1007.35%
CAGR (annuo composto)              +23.47%         +10.58%
Volatilita' annua                    24.0%           18.6%
Sharpe                                1.00            0.64
Sortino                               1.45            0.90
Max drawdown                       -31.87%         -55.53%
Calmar                                0.74            0.19
Anni positivi                        79.2%           87.5%
Anno peggiore                      -13.05%         -37.18%
Anno migliore                     +102.16%         +31.62%
```

```toml
top_n = 12
rebalance_days = 21
hold_buffer = 1.2214496511665558
w_mom_12_1 = 0.5066614349152025
w_mom_6 = 1.3824192492088656
w_mom_3 = 0.14608752505716915
w_rev_1m = -0.25826343410277686
w_quality = 0.7652627848115574
w_low_vol = -0.4740599221118831
w_model = 0.8001643889844697
w_ind = 0.0
w_high = 0.0
trend_filter = true
min_score = 0.20485067706203886
vol_power = 0.022022103687543537
score_power = 1.3330496245185097
max_weight = 0.2494058190524128
target_vol = 0.37695911007618826
max_exposure = 1.0
use_regime = true
exp_neutral = 0.8851475839601713
exp_risk_off = 0.7519655357170492
exp_crisis = 0.434191050362971
regime_trigger = false
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = true
safe_haven_max = 0.32532782760913703
regime_slow = false
core_fill = 0.4994494786281599
core_weight = 0.0
resize_held = true
tax_hold = 0.0
cluster_corr = 1.0
cluster_cap_base = 0.555163045736083
cluster_cap_mom = 1.716305452862886
cluster_cap_sent = 0.7415727781055899
min_confirm = 4
conv_k = 0.6554150625954651
cat_stop = 0.22933297523465762
lock_trigger = 0.0
lock_trail = 0.2118239234372576
dd_daily = false
pyr_trigger = 0.1635183848129126
pyr_boost = 0.49645444099668823
eq_curve_ma = 0
eq_curve_cut = 0.7087469513798884
fast_entry = true
fast_breakout = 55
fast_relvol = 1.0667045309073033
fast_w = 0.1031594477742372
fast_max = 1
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.5
min_trade_frac = 0.06851492363130145
```

Membro ensemble 2:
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

Membro ensemble 3:
```toml
top_n = 5
rebalance_days = 15
hold_buffer = 2.267865824745738
w_mom_12_1 = 1.406005678512014
w_mom_6 = 1.1321646271851575
w_mom_3 = 0.6464788895900069
w_rev_1m = -0.0018508642867258729
w_quality = 0.6865590754315465
w_low_vol = -0.23482203957031905
w_model = 0.8501679322412675
w_ind = 0.0
w_high = 0.0
trend_filter = true
min_score = 0.4211770011468112
vol_power = 0.4123089358334078
score_power = 1.4273800554108869
max_weight = 0.30944871116583994
target_vol = 0.38191538852088597
max_exposure = 1.0
use_regime = true
exp_neutral = 0.9625799384988852
exp_risk_off = 0.47817680001663504
exp_crisis = 0.1478476043118816
regime_trigger = false
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = false
safe_haven_max = 0.5101375091101807
regime_slow = true
core_fill = 0.5022563644900202
core_weight = 0.0
resize_held = true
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
min_trade_frac = 0.03338894497791469
```

Membro ensemble 4:
```toml
top_n = 6
rebalance_days = 5
hold_buffer = 2.9273848130005495
w_mom_12_1 = 0.80519254287433
w_mom_6 = 1.1127088943574885
w_mom_3 = 0.3672249356841031
w_rev_1m = -0.009345192561608151
w_quality = 0.19286875720049057
w_low_vol = -0.18620601755533595
w_model = 0.99987024282
w_ind = 0.0
w_high = 0.0
trend_filter = true
min_score = -0.03754313513811036
vol_power = 0.34638106396182
score_power = 0.43959828178025406
max_weight = 0.3194712558727004
target_vol = 0.0
max_exposure = 1.0
use_regime = false
exp_neutral = 0.837736916140332
exp_risk_off = 0.38460185385742296
exp_crisis = 0.38460185385742296
regime_trigger = false
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = false
safe_haven_max = 0.9404693117082481
regime_slow = true
core_fill = 0.0
core_weight = 0.0
resize_held = false
tax_hold = 0.9548435126052179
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
min_trade_frac = 0.009287407180958574
```

Membro ensemble 5:
```toml
top_n = 5
rebalance_days = 15
hold_buffer = 2.267865824745738
w_mom_12_1 = 1.406005678512014
w_mom_6 = 1.1321646271851575
w_mom_3 = 0.6464788895900069
w_rev_1m = -0.0018508642867258729
w_quality = 0.6865590754315465
w_low_vol = -0.23482203957031905
w_model = 0.8501679322412675
w_ind = 0.0
w_high = 0.0
trend_filter = true
min_score = 0.4211770011468112
vol_power = 0.4123089358334078
score_power = 1.4273800554108869
max_weight = 0.30944871116583994
target_vol = 0.38191538852088597
max_exposure = 1.0
use_regime = true
exp_neutral = 0.9625799384988852
exp_risk_off = 0.47817680001663504
exp_crisis = 0.1478476043118816
regime_trigger = false
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = false
safe_haven_max = 0.5101375091101807
regime_slow = true
core_fill = 0.5022563644900202
core_weight = 0.0
resize_held = true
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
min_trade_frac = 0.03338894497791469
```

Membro ensemble 6:
```toml
top_n = 5
rebalance_days = 10
hold_buffer = 3.495421232422011
w_mom_12_1 = 1.1576193456414618
w_mom_6 = 0.6516567768915534
w_mom_3 = 0.8136747663232331
w_rev_1m = 0.3255830187377031
w_quality = 0.07096104891202737
w_low_vol = -0.22995683745434342
w_model = 0.7801155408988352
w_ind = 0.0
w_high = 0.0
trend_filter = true
min_score = -0.37980873931505776
vol_power = 0.15444764192057292
score_power = 0.5216043743225973
max_weight = 0.36008832750560016
target_vol = 0.0
max_exposure = 1.0
use_regime = true
exp_neutral = 0.8429671001825668
exp_risk_off = 0.5243381500897961
exp_crisis = 0.33066568592433965
regime_trigger = false
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = false
safe_haven_max = 0.34109750603333444
regime_slow = true
core_fill = 0.0
core_weight = 0.0
resize_held = true
tax_hold = 0.0
cluster_corr = 1.0
cluster_cap_base = 0.37709415226873033
cluster_cap_mom = 1.1517570679313627
cluster_cap_sent = 0.6644003511162984
min_confirm = 0
conv_k = 0.9259665876896592
cat_stop = 0.0
lock_trigger = 0.0
lock_trail = 0.3177633894375894
dd_daily = true
pyr_trigger = 0.09087094066163101
pyr_boost = 1.0275952365730492
eq_curve_ma = 100
eq_curve_cut = 0.7233850728145312
fast_entry = false
fast_breakout = 55
fast_relvol = 2.313311327139131
fast_w = 0.17218265809540056
fast_max = 2
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.5
min_trade_frac = 0.09670876022156832
```

Membro ensemble 7:
```toml
top_n = 6
rebalance_days = 5
hold_buffer = 2.9273848130005495
w_mom_12_1 = 0.80519254287433
w_mom_6 = 1.1127088943574885
w_mom_3 = 0.3672249356841031
w_rev_1m = -0.009345192561608151
w_quality = 0.19286875720049057
w_low_vol = -0.18620601755533595
w_model = 0.99987024282
w_ind = 0.0
w_high = 0.0
trend_filter = true
min_score = -0.03754313513811036
vol_power = 0.34638106396182
score_power = 0.43959828178025406
max_weight = 0.3194712558727004
target_vol = 0.0
max_exposure = 1.0
use_regime = false
exp_neutral = 0.837736916140332
exp_risk_off = 0.38460185385742296
exp_crisis = 0.38460185385742296
regime_trigger = false
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = false
safe_haven_max = 0.9404693117082481
regime_slow = true
core_fill = 0.0
core_weight = 0.0
resize_held = false
tax_hold = 0.9548435126052179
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
min_trade_frac = 0.009287407180958574
```

Membro ensemble 8:
```toml
top_n = 5
rebalance_days = 10
hold_buffer = 2.1814164269375818
w_mom_12_1 = 0.08986460813725328
w_mom_6 = 0.8381401561424865
w_mom_3 = 0.4761105290104135
w_rev_1m = 0.13326725096002867
w_quality = 0.014703660974567212
w_low_vol = -0.1912292290351288
w_model = 0.2511389367717891
w_ind = 0.0
w_high = 0.0
trend_filter = true
min_score = 0.4993960055447888
vol_power = 0.5874302346326318
score_power = 0.32848111014231274
max_weight = 0.35653533794291703
target_vol = 0.0
max_exposure = 1.0
use_regime = true
exp_neutral = 0.5995093204427853
exp_risk_off = 0.19144326439749515
exp_crisis = 0.19144326439749515
regime_trigger = false
atr_stop_mult = 0.0
dd_brake = 0.27469502542620305
safe_haven = true
safe_haven_max = 0.7614896962295252
regime_slow = false
core_fill = 0.7279172086411914
core_weight = 0.0
resize_held = true
tax_hold = 0.0
cluster_corr = 0.7787431719893436
cluster_cap_base = 0.7565221440516208
cluster_cap_mom = 0.6985889640196716
cluster_cap_sent = 0.17394445479263787
min_confirm = 3
conv_k = 0.0
cat_stop = 0.4088855579895047
lock_trigger = 0.0
lock_trail = 0.14119140660022883
dd_daily = true
pyr_trigger = 0.0
pyr_boost = 1.1040222962248962
eq_curve_ma = 0
eq_curve_cut = 0.517038801146173
fast_entry = true
fast_breakout = 20
fast_relvol = 2.1186191896031534
fast_w = 0.09813954217530255
fast_max = 2
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.44793404079332416
min_trade_frac = 0.09295695150830469
```

Membro ensemble 9:
```toml
top_n = 6
rebalance_days = 42
hold_buffer = 1.6174951897818428
w_mom_12_1 = 0.8233841666295282
w_mom_6 = 0.8917435102492836
w_mom_3 = 0.9655573521774872
w_rev_1m = -0.03051898089770566
w_quality = 0.598595070463011
w_low_vol = -0.01909770592896537
w_model = 1.4848979108100946
w_ind = 0.0
w_high = 0.0
trend_filter = false
min_score = 0.10382243379411649
vol_power = 0.005000229473266504
score_power = 1.192281497844999
max_weight = 0.36566959951340905
target_vol = 0.0
max_exposure = 1.0
use_regime = true
exp_neutral = 0.5739929944637477
exp_risk_off = 0.4395869983465998
exp_crisis = 0.1303635183570705
regime_trigger = true
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = true
safe_haven_max = 0.5519087391671388
regime_slow = true
core_fill = 0.40766452100355666
core_weight = 0.0
resize_held = true
tax_hold = 2.5229958522232696
cluster_corr = 1.0
cluster_cap_base = 0.27346452717405795
cluster_cap_mom = 0.47337267187603693
cluster_cap_sent = 0.2996258930332185
min_confirm = 0
conv_k = 0.0
cat_stop = 0.43167952694023826
lock_trigger = 0.0
lock_trail = 0.34749704325658326
dd_daily = false
pyr_trigger = 0.0
pyr_boost = 1.3112615194738686
eq_curve_ma = 0
eq_curve_cut = 0.5072646096398199
fast_entry = false
fast_breakout = 20
fast_relvol = 1.3111114081515098
fast_w = 0.19100798777411687
fast_max = 1
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 126
rel_core = 0.21163394159986135
min_trade_frac = 0.08977534460645907
```

Membro ensemble 10:
```toml
top_n = 3
rebalance_days = 15
hold_buffer = 2.9002503125668575
w_mom_12_1 = 1.0001093507038012
w_mom_6 = 0.5078120457956393
w_mom_3 = 0.029071374256868898
w_rev_1m = -0.6085048018481463
w_quality = 0.9247676430148444
w_low_vol = -0.3176717737704192
w_model = 0.8238673154398535
w_ind = 0.31900824405452854
w_high = 0.0
trend_filter = true
min_score = -0.4733195697536561
vol_power = 1.078204916802623
score_power = 0.9860921079466135
max_weight = 0.49216546524766136
target_vol = 0.3228738233873907
max_exposure = 1.0
use_regime = true
exp_neutral = 0.8165855558698871
exp_risk_off = 0.6306389297073571
exp_crisis = 0.38276213911332946
regime_trigger = false
atr_stop_mult = 0.0
dd_brake = 0.2301305452016296
safe_haven = true
safe_haven_max = 0.9757877549616019
regime_slow = true
core_fill = 0.7881202934560715
core_weight = 0.0
resize_held = true
tax_hold = 0.39413850235736786
cluster_corr = 1.0
cluster_cap_base = 0.21798523604804065
cluster_cap_mom = 0.5733340782063432
cluster_cap_sent = 0.23914938584590928
min_confirm = 5
conv_k = 1.3881965080408358
cat_stop = 0.0
lock_trigger = 0.0
lock_trail = 0.34246881419920155
dd_daily = false
pyr_trigger = 0.0
pyr_boost = 0.47978914546163576
eq_curve_ma = 200
eq_curve_cut = 0.7610966805166228
fast_entry = true
fast_breakout = 20
fast_relvol = 1.761663670247109
fast_w = 0.15040089972202267
fast_max = 1
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.3764878168001271
min_trade_frac = 0.00938609186571826
```

Parametri salvati in C:\Users\david\AEGIS_calc\out\cal_v14_USA_1.toml | report in RISULTATI_cal_v14_USA_1.md | tempo 47s
