# AEGIS - risultati della calibrazione

Generato il 2026-12-02 02:59 con 2000 prove per fold. Capitale 10000, costi e tasse italiane inclusi.

## Walk-forward out-of-sample (2013-06-14 -> 2026-11-30)

Per ogni finestra di test i parametri sono stati scelti solo con i dati precedenti.

```
                           AEGIS calibrato  Param. default         EXSA.DE
Rendimento totale                 +367.77%        +161.87%        +188.61%
CAGR (annuo composto)              +12.14%          +7.41%          +8.19%
Volatilita' annua                    18.3%           17.4%           16.0%
Sharpe                                0.71            0.50            0.57
Sortino                               0.99            0.67            0.78
Max drawdown                       -24.63%         -24.76%         -35.75%
Calmar                                0.49            0.30            0.23
Anni positivi                        71.4%           64.3%           78.6%
Anno peggiore                      -13.16%         -11.84%         -11.60%
Anno migliore                      +66.51%         +25.15%         +27.40%
```

AEGIS e' gia' al netto di commissioni e tasse; il benchmark buy & hold e' al lordo. CAGR del benchmark venduto alla fine e tassato al 26%: +6.68%

| Test | AEGIS | Benchmark | Default | Max DD | Titoli | Ribil. | Stop ATR | Target vol |
|---|---|---|---|---|---|---|---|---|
| 2013-06-14 -> 2015-06-16 | +29.29% | +37.09% | +13.93% | -22.10% | 4 | 15 | 0.0 | 0.34 |
| 2015-06-17 -> 2017-06-08 | +14.95% | +5.43% | +31.30% | -22.25% | 8 | 42 | 0.0 | 0.28 |
| 2017-06-09 -> 2019-06-05 | +3.95% | +0.33% | +7.27% | -24.63% | 7 | 15 | 0.0 | 0.21 |
| 2019-06-06 -> 2021-06-04 | +49.27% | +25.34% | +9.74% | -17.00% | 8 | 63 | 0.0 | 0.36 |
| 2021-06-07 -> 2023-05-23 | +0.45% | +7.12% | +6.17% | -24.58% | 4 | 63 | 0.0 | 0.32 |
| 2023-05-24 -> 2025-05-16 | +83.49% | +22.96% | +38.38% | -21.72% | 7 | 63 | 0.0 | 0.35 |
| 2025-05-19 -> 2026-11-30 | +10.06% | +20.11% | +1.21% | -19.23% | 11 | 42 | 0.0 | 0.36 |

## Monte Carlo su rendimenti out-of-sample (1 anno, 5000 percorsi)

- Rendimento: P5 -16.54% / mediana +11.95% / P95 +49.91%
- Probabilita' di chiudere l'anno in perdita: 26.7%
- Drawdown nell'anno: mediano -14.77%, peggiore 5% -27.87%

## Parametri finali (calibrati su tutto lo storico, obiettivo 0.1295)

Performance in-sample (ottimistica per costruzione, usare il walk-forward come stima):

```
                                     AEGIS         EXSA.DE
Rendimento totale                 +500.53%        +311.01%
CAGR (annuo composto)              +10.84%          +8.45%
Volatilita' annua                    18.1%           16.5%
Sharpe                                0.65            0.57
Sortino                               0.90            0.79
Max drawdown                       -34.12%         -35.75%
Calmar                                0.32            0.24
Anni positivi                        72.2%           77.8%
Anno peggiore                      -24.50%         -11.60%
Anno migliore                      +38.58%         +27.40%
```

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

Membro ensemble 2:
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

Membro ensemble 5:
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

Membro ensemble 6:
```toml
top_n = 5
rebalance_days = 63
hold_buffer = 3.0679195824333148
w_mom_12_1 = 0.34735677001335263
w_mom_6 = 0.6225841370501587
w_mom_3 = 0.9708094290774623
w_rev_1m = -0.1350443321965784
w_quality = 0.26063421424557354
w_low_vol = 0.6210578916810525
w_model = 0.18864651391904563
trend_filter = true
min_score = 0.10613447031167111
vol_power = 0.831182310779495
score_power = 0.5470986911826825
max_weight = 0.3994601334213824
target_vol = 0.3946560619676933
max_exposure = 1.0
use_regime = false
exp_neutral = 0.8723391542965204
exp_risk_off = 0.3849207907043699
exp_crisis = 0.206053951710659
regime_trigger = false
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = true
safe_haven_max = 0.7105708117799687
regime_slow = true
core_fill = 0.3246090489159886
core_weight = 0.0
resize_held = false
tax_hold = 1.97674912916202
cluster_corr = 0.6982048645711998
cluster_cap_base = 0.5628951268197367
cluster_cap_mom = 1.5308589674589643
cluster_cap_sent = 0.04426492589480646
min_confirm = 0
conv_k = 0.9521263974818284
cat_stop = 0.0
lock_trigger = 1.0481043953567555
lock_trail = 0.24794116454182777
dd_daily = true
pyr_trigger = 0.0
pyr_boost = 1.1946215618413147
eq_curve_ma = 0
eq_curve_cut = 0.6303989303219131
fast_entry = true
fast_breakout = 55
fast_relvol = 1.2702448116432001
fast_w = 0.1239376408506955
fast_max = 1
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.5
min_trade_frac = 0.07610450131186658
```

Membro ensemble 7:
```toml
top_n = 8
rebalance_days = 21
hold_buffer = 3.727903049732462
w_mom_12_1 = 0.27370185020585036
w_mom_6 = 0.28176356125810376
w_mom_3 = 0.8630950190833109
w_rev_1m = 0.3084365118273966
w_quality = 0.8478791373081644
w_low_vol = 0.1281181873557481
w_model = 1.2524595609474707
trend_filter = true
min_score = 0.03239351894166331
vol_power = 1.2308915677270447
score_power = 0.766648816465992
max_weight = 0.27850588026839773
target_vol = 0.20196851463069104
max_exposure = 1.0
use_regime = false
exp_neutral = 0.9162269243987813
exp_risk_off = 0.7151408434960127
exp_crisis = 0.14644712113245173
regime_trigger = true
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = false
safe_haven_max = 0.9667619491366706
regime_slow = false
core_fill = 0.9163836437770798
core_weight = 0.0
resize_held = true
tax_hold = 0.41859843792439866
cluster_corr = 0.7678816274023885
cluster_cap_base = 0.5825036931100265
cluster_cap_mom = 1.2721952488071313
cluster_cap_sent = 0.7645374893641741
min_confirm = 0
conv_k = 0.0
cat_stop = 0.0
lock_trigger = 1.1041403902673756
lock_trail = 0.3045233660007689
dd_daily = true
pyr_trigger = 0.0
pyr_boost = 0.2643641686887729
eq_curve_ma = 0
eq_curve_cut = 0.771230377221854
fast_entry = false
fast_breakout = 20
fast_relvol = 1.19406803085471
fast_w = 0.2299582480608024
fast_max = 2
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.5
min_trade_frac = 0.07656991860063059
```

Membro ensemble 8:
```toml
top_n = 12
rebalance_days = 15
hold_buffer = 3.2935441791672377
w_mom_12_1 = 0.8298520444226304
w_mom_6 = 0.029298596903850505
w_mom_3 = 0.6014733093847959
w_rev_1m = 0.34631605054107806
w_quality = 0.13031864163629736
w_low_vol = 0.646537578858484
w_model = 1.0458242037154188
trend_filter = false
min_score = -0.20913980085510042
vol_power = 0.36813206867536896
score_power = 0.148843869400754
max_weight = 0.11134347077489909
target_vol = 0.3880003426665892
max_exposure = 1.0
use_regime = true
exp_neutral = 0.8740997288938064
exp_risk_off = 0.7773609790948545
exp_crisis = 0.019684098184666765
regime_trigger = false
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = true
safe_haven_max = 0.6233742722748099
regime_slow = true
core_fill = 0.3302102963414801
core_weight = 0.0
resize_held = false
tax_hold = 0.2890222228668363
cluster_corr = 0.5341419136743112
cluster_cap_base = 0.467937069631939
cluster_cap_mom = 0.22244659227233843
cluster_cap_sent = 0.12360164214427583
min_confirm = 0
conv_k = 0.5258093715360312
cat_stop = 0.0
lock_trigger = 0.0
lock_trail = 0.34208347396321437
dd_daily = true
pyr_trigger = 0.5956557318598077
pyr_boost = 1.1856547372122426
eq_curve_ma = 0
eq_curve_cut = 0.5969695173399903
fast_entry = false
fast_breakout = 20
fast_relvol = 2.204382920873236
fast_w = 0.18126347553338412
fast_max = 1
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.5
min_trade_frac = 0.053917672568497534
```

Membro ensemble 9:
```toml
top_n = 8
rebalance_days = 63
hold_buffer = 2.9154988700098725
w_mom_12_1 = 0.4236434212221718
w_mom_6 = 1.2796898088053648
w_mom_3 = 0.04251941583009877
w_rev_1m = 0.33148903856954925
w_quality = 0.22104444042537175
w_low_vol = 0.7725009524833331
w_model = 1.2970776494153484
trend_filter = true
min_score = -0.304641499951795
vol_power = 0.8309023902844132
score_power = 0.8937465512707796
max_weight = 0.4879000117369632
target_vol = 0.28634714773909825
max_exposure = 1.0
use_regime = false
exp_neutral = 0.8633578945067931
exp_risk_off = 0.5911402117623116
exp_crisis = 0.11725981047040812
regime_trigger = true
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = true
safe_haven_max = 0.20855716803865293
regime_slow = false
core_fill = 0.570593106079242
core_weight = 0.17262289596808442
resize_held = false
tax_hold = 0.0
cluster_corr = 1.0
cluster_cap_base = 0.4985150101091173
cluster_cap_mom = 0.983354003384894
cluster_cap_sent = 0.22079062762963253
min_confirm = 3
conv_k = 0.0
cat_stop = 0.2774545757097654
lock_trigger = 0.0
lock_trail = 0.1787787721006438
dd_daily = false
pyr_trigger = 0.0
pyr_boost = 0.41716636740118584
eq_curve_ma = 0
eq_curve_cut = 0.8972846465145952
fast_entry = false
fast_breakout = 20
fast_relvol = 1.3010890507539092
fast_w = 0.18632582750103477
fast_max = 2
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.5
min_trade_frac = 0.015390551940751963
```

Membro ensemble 10:
```toml
top_n = 7
rebalance_days = 10
hold_buffer = 2.398245104000482
w_mom_12_1 = 0.7039258118384684
w_mom_6 = 1.0443926658559548
w_mom_3 = 0.4583847988019436
w_rev_1m = -0.0832918151546379
w_quality = 0.4956617090059958
w_low_vol = -0.27475747878786067
w_model = 0.49448970992586605
trend_filter = true
min_score = -0.14916398595994895
vol_power = 0.6240172189250017
score_power = 0.41320527025371356
max_weight = 0.13051977901998255
target_vol = 0.20388252583968752
max_exposure = 1.0
use_regime = false
exp_neutral = 0.8098254825189943
exp_risk_off = 0.6392839174251863
exp_crisis = 0.21572341513093385
regime_trigger = true
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = true
safe_haven_max = 0.8995221653063941
regime_slow = false
core_fill = 0.9239735237907523
core_weight = 0.0
resize_held = false
tax_hold = 0.7044085218191822
cluster_corr = 1.0
cluster_cap_base = 0.2783705453409456
cluster_cap_mom = 1.854931235125048
cluster_cap_sent = 0.5355840943868924
min_confirm = 5
conv_k = 1.7022883823029797
cat_stop = 0.0
lock_trigger = 0.0
lock_trail = 0.2494657305970067
dd_daily = true
pyr_trigger = 0.21112498195563184
pyr_boost = 1.326877149401005
eq_curve_ma = 0
eq_curve_cut = 0.7950733740007623
fast_entry = true
fast_breakout = 55
fast_relvol = 2.2800088124091724
fast_w = 0.13748228809983956
fast_max = 2
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.9787092065451577
min_trade_frac = 0.03185586317003142
```
