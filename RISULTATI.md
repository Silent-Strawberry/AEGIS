# AEGIS - risultati della calibrazione

Generato il 2026-12-02 02:58 con 2000 prove per fold. Capitale 10000, costi e tasse italiane inclusi.

## Walk-forward out-of-sample (2009-01-05 -> 2026-11-30)

Per ogni finestra di test i parametri sono stati scelti solo con i dati precedenti.

```
                           AEGIS calibrato  Param. default             SPY
Rendimento totale                +2983.66%       +1342.25%        +898.92%
CAGR (annuo composto)              +21.11%         +16.08%         +13.72%
Volatilita' annua                    22.6%           19.4%           17.8%
Sharpe                                0.96            0.87            0.81
Sortino                               1.37            1.23            1.15
Max drawdown                       -26.73%         -24.44%         -33.82%
Calmar                                0.79            0.66            0.41
Anni positivi                        83.3%           77.8%           88.9%
Anno peggiore                      -14.32%         -16.90%         -18.52%
Anno migliore                      +70.17%         +58.53%         +31.62%
```

AEGIS e' gia' al netto di commissioni e tasse; il benchmark buy & hold e' al lordo. CAGR del benchmark venduto alla fine e tassato al 26%: +12.04%

| Test | AEGIS | Benchmark | Default | Max DD | Titoli | Ribil. | Stop ATR | Target vol |
|---|---|---|---|---|---|---|---|---|
| 2009-01-05 -> 2011-01-03 | +54.92% | +41.20% | +36.59% | -14.98% | 6 | 21 | 0.0 | 0.00 |
| 2011-01-04 -> 2013-01-04 | +11.26% | +18.91% | +22.33% | -21.31% | 5 | 10 | 0.0 | 0.20 |
| 2013-01-07 -> 2015-01-06 | +80.68% | +40.55% | +62.66% | -19.39% | 8 | 21 | 0.0 | 0.28 |
| 2015-01-07 -> 2017-01-05 | +86.44% | +16.85% | +75.02% | -13.97% | 4 | 5 | 0.0 | 0.38 |
| 2017-01-06 -> 2019-01-08 | +51.37% | +16.66% | +30.12% | -20.27% | 5 | 15 | 0.0 | 0.37 |
| 2019-01-09 -> 2021-01-07 | +87.69% | +51.77% | +61.40% | -22.09% | 4 | 42 | 0.0 | 0.24 |
| 2021-01-08 -> 2023-01-09 | -1.42% | +4.56% | -6.02% | -22.70% | 5 | 10 | 0.0 | 0.34 |
| 2023-01-10 -> 2025-01-13 | +79.09% | +53.02% | +62.84% | -21.32% | 3 | 15 | 0.0 | 0.00 |
| 2025-01-14 -> 2026-11-30 | +5.88% | +27.89% | -5.67% | -26.73% | 4 | 10 | 0.0 | 0.31 |

## Monte Carlo su rendimenti out-of-sample (1 anno, 5000 percorsi)

- Rendimento: P5 -13.90% / mediana +21.31% / P95 +72.35%
- Probabilita' di chiudere l'anno in perdita: 17.5%
- Drawdown nell'anno: mediano -16.14%, peggiore 5% -29.75%

## Parametri finali (calibrati su tutto lo storico, obiettivo 0.2029)

Performance in-sample (ottimistica per costruzione, usare il walk-forward come stima):

```
                                     AEGIS             SPY
Rendimento totale               +14443.52%       +1007.35%
CAGR (annuo composto)              +23.15%         +10.58%
Volatilita' annua                    24.1%           18.6%
Sharpe                                0.99            0.64
Sortino                               1.42            0.90
Max drawdown                       -31.57%         -55.53%
Calmar                                0.73            0.19
Anni positivi                        75.0%           87.5%
Anno peggiore                      -14.11%         -37.18%
Anno migliore                      +96.51%         +31.62%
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

Membro ensemble 3:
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

Membro ensemble 4:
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

Membro ensemble 7:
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

Membro ensemble 8:
```toml
top_n = 12
rebalance_days = 21
hold_buffer = 1.0875128909258078
w_mom_12_1 = 1.1913342590261606
w_mom_6 = 0.5169578526418162
w_mom_3 = 0.8824969122570163
w_rev_1m = 0.23798893203945992
w_quality = 0.7385072847456289
w_low_vol = -0.32622404823711176
w_model = 0.018792030842159968
trend_filter = true
min_score = 0.04148632712280276
vol_power = 0.177849423761669
score_power = 1.2801038903263393
max_weight = 0.23643538906304074
target_vol = 0.3461358006197959
max_exposure = 1.0
use_regime = true
exp_neutral = 0.9487394424316743
exp_risk_off = 0.7229828249624737
exp_crisis = 0.058370275865643695
regime_trigger = false
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = true
safe_haven_max = 0.9832767464081609
regime_slow = true
core_fill = 0.8084790044952903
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
min_trade_frac = 0.05628683696014929
```

Membro ensemble 9:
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

Membro ensemble 10:
```toml
top_n = 3
rebalance_days = 42
hold_buffer = 2.940067073170312
w_mom_12_1 = 0.24755995769016947
w_mom_6 = 1.046815618717225
w_mom_3 = 0.08027734489508509
w_rev_1m = -0.560478078557059
w_quality = 0.7664320873180375
w_low_vol = -0.17944133475853652
w_model = 0.5958536355050746
trend_filter = true
min_score = 0.18031968483366478
vol_power = 1.328757059649443
score_power = 0.2076658226566983
max_weight = 0.49631071024035023
target_vol = 0.3854528205033724
max_exposure = 1.0
use_regime = true
exp_neutral = 0.8166238488896639
exp_risk_off = 0.2779697245555939
exp_crisis = 0.2779697245555939
regime_trigger = false
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = true
safe_haven_max = 0.255181356417582
regime_slow = true
core_fill = 0.5140896256920784
core_weight = 0.0
resize_held = true
tax_hold = 2.056816501626222
cluster_corr = 0.5809892883676782
cluster_cap_base = 0.5577273864907499
cluster_cap_mom = 0.020379930993913664
cluster_cap_sent = 0.285753475587891
min_confirm = 4
conv_k = 1.740758765179361
cat_stop = 0.2523608462748341
lock_trigger = 0.6089322482368688
lock_trail = 0.32112883473109066
dd_daily = false
pyr_trigger = 0.08687967081253764
pyr_boost = 0.34815215899760793
eq_curve_ma = 0
eq_curve_cut = 0.6276002103554168
fast_entry = true
fast_breakout = 20
fast_relvol = 1.444086089947405
fast_w = 0.19958432602401094
fast_max = 2
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.7518835063563616
min_trade_frac = 0.0660563212231046
```
