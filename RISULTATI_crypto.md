# AEGIS - risultati della calibrazione

Generato il 2026-12-02 20:26 con 2000 prove per fold. Capitale 10000, costi e tasse italiane inclusi.

## Walk-forward out-of-sample (2019-11-26 -> 2026-12-01)

Per ogni finestra di test i parametri sono stati scelti solo con i dati precedenti.

```
                           AEGIS calibrato  Param. default         BTC-USD
Rendimento totale                 +128.33%         +80.21%        +735.95%
CAGR (annuo composto)              +12.49%          +8.76%         +35.35%
Volatilita' annua                    33.7%           36.7%           58.5%
Sharpe                                0.51            0.40            0.80
Sortino                               0.74            0.59            1.17
Max drawdown                       -50.67%         -61.66%         -73.83%
Calmar                                0.25            0.14            0.48
Anni positivi                        50.0%           50.0%           50.0%
Anno peggiore                      -33.41%         -30.74%         -61.91%
Anno migliore                      +62.66%         +72.70%        +267.18%
```

AEGIS e' gia' al netto di commissioni e tasse; il benchmark buy & hold e' al lordo. CAGR del benchmark venduto alla fine e tassato al 33%: +29.02%

| Test | AEGIS | Benchmark | Default | Max DD | Titoli | Ribil. | Stop ATR | Target vol |
|---|---|---|---|---|---|---|---|---|
| 2019-11-26 -> 2021-10-29 | +135.67% | +718.98% | +127.95% | -23.92% | 4 | 10 | 0.0 | 0.00 |
| 2021-11-01 -> 2023-10-05 | -35.74% | -51.01% | -45.88% | -49.62% | 9 | 21 | 0.0 | 0.00 |
| 2023-10-06 -> 2025-09-10 | +68.32% | +273.19% | +51.94% | -29.33% | 9 | 5 | 7.7 | 0.00 |
| 2025-09-11 -> 2026-12-01 | -10.42% | -43.74% | -3.85% | -24.28% | 11 | 15 | 0.0 | 0.00 |

## Monte Carlo su rendimenti out-of-sample (1 anno, 5000 percorsi)

- Rendimento: P5 -32.14% / mediana +10.46% / P95 +99.30%
- Probabilita' di chiudere l'anno in perdita: 38.1%
- Drawdown nell'anno: mediano -26.17%, peggiore 5% -43.42%

## Parametri finali (calibrati su tutto lo storico, obiettivo 0.1899)

Performance in-sample (ottimistica per costruzione, usare il walk-forward come stima):

```
                                     AEGIS         BTC-USD
Rendimento totale                 +677.68%       +5544.39%
CAGR (annuo composto)              +22.99%         +50.22%
Volatilita' annua                    33.8%           65.7%
Sharpe                                0.76            0.93
Sortino                               1.15            1.39
Max drawdown                       -50.64%         -82.47%
Calmar                                0.45            0.61
Anni positivi                        60.0%           60.0%
Anno peggiore                      -26.87%         -73.34%
Anno migliore                     +257.02%       +1164.48%
```

```toml
top_n = 6
rebalance_days = 42
hold_buffer = 1.2963001002663426
w_mom_12_1 = 0.3389183402465671
w_mom_6 = 0.4269023555721143
w_mom_3 = 0.4171299368382624
w_rev_1m = -0.007180274016737265
w_quality = 0.4973635742854836
w_low_vol = 0.11360762411454417
w_model = 1.0715761787231943
w_ind = 0.21108840465813572
w_high = 0.0
trend_filter = false
min_score = -0.05373562299495771
vol_power = 1.1513941763879632
score_power = 0.9063800948638601
max_weight = 0.32712997134241945
target_vol = 0.17331930768275638
max_exposure = 1.0
use_regime = true
exp_neutral = 0.6553598232169866
exp_risk_off = 0.1681520003824824
exp_crisis = 0.1681520003824824
regime_trigger = false
atr_stop_mult = 0.0
dd_brake = 0.1756805092636497
safe_haven = true
safe_haven_max = 0.32762229374818597
regime_slow = false
core_fill = 0.0
core_weight = 0.0
resize_held = true
tax_hold = 1.9135534955157616
cluster_corr = 0.47791914376429395
cluster_cap_base = 0.24912193101316718
cluster_cap_mom = 1.6325426962187257
cluster_cap_sent = 0.5574026751928325
min_confirm = 6
conv_k = 0.0
cat_stop = 0.0
lock_trigger = 0.0
lock_trail = 0.2198329624664048
dd_daily = false
pyr_trigger = 0.15823249807974607
pyr_boost = 0.2009877446092786
harvest_loss = 0.0
eq_curve_ma = 0
eq_curve_cut = 0.8219503570850542
fast_entry = true
fast_breakout = 20
fast_relvol = 1.1616813709924254
fast_w = 0.1329835951237388
fast_max = 1
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 63
rel_core = 0.5431137906772096
min_trade_frac = 0.096579678582267
```

Membro ensemble 2:
```toml
top_n = 5
rebalance_days = 10
hold_buffer = 3.836534143948122
w_mom_12_1 = 0.7184882827377643
w_mom_6 = 0.2658707822170233
w_mom_3 = 0.8372261742176357
w_rev_1m = -0.17572257832014293
w_quality = 0.3415577544334414
w_low_vol = 0.49833532602735686
w_model = 1.2559285478392757
w_ind = 0.5340243357011397
w_high = 0.0
trend_filter = false
min_score = 0.4034320831331215
vol_power = 1.2131137711738356
score_power = 0.8620122948770211
max_weight = 0.23550324170430612
target_vol = 0.29121815328979306
max_exposure = 1.0
use_regime = true
exp_neutral = 0.8510810796502261
exp_risk_off = 0.014752598094061042
exp_crisis = 0.014752598094061042
regime_trigger = true
atr_stop_mult = 0.0
dd_brake = 0.0
safe_haven = false
safe_haven_max = 0.4665723228449299
regime_slow = true
core_fill = 0.0
core_weight = 0.0
resize_held = true
tax_hold = 0.0
cluster_corr = 1.0
cluster_cap_base = 0.2643974261552612
cluster_cap_mom = 1.2657522568696278
cluster_cap_sent = 0.8126992523667869
min_confirm = 6
conv_k = 1.5788905390015113
cat_stop = 0.0
lock_trigger = 0.7867911114381511
lock_trail = 0.38687976436181415
dd_daily = false
pyr_trigger = 0.3743442074643538
pyr_boost = 0.992207595614168
harvest_loss = 0.0
eq_curve_ma = 200
eq_curve_cut = 0.770736521456957
fast_entry = true
fast_breakout = 55
fast_relvol = 2.0956973271897406
fast_w = 0.18114346962554662
fast_max = 3
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 63
rel_core = 0.4070013564258661
min_trade_frac = 0.008331065170078112
```

Membro ensemble 3:
```toml
top_n = 8
rebalance_days = 5
hold_buffer = 3.3938179955985075
w_mom_12_1 = 0.4322794951091614
w_mom_6 = 0.49610459572771837
w_mom_3 = 0.9910012540256392
w_rev_1m = 0.2715540478035863
w_quality = 0.7769313569926981
w_low_vol = 0.39214829910467386
w_model = 1.3094319795414875
w_ind = 0.0
w_high = 0.5521630412262084
trend_filter = true
min_score = 0.17831363521389898
vol_power = 1.3564074001934663
score_power = 1.4678071873202951
max_weight = 0.34207711056688633
target_vol = 0.3280898330906663
max_exposure = 1.0
use_regime = true
exp_neutral = 0.887976782223775
exp_risk_off = 0.16097811385120073
exp_crisis = 0.16097811385120073
regime_trigger = true
atr_stop_mult = 0.0
dd_brake = 0.22005221482030346
safe_haven = true
safe_haven_max = 0.3608457931508568
regime_slow = false
core_fill = 0.30154621729987036
core_weight = 0.0
resize_held = true
tax_hold = 2.2395304669272345
cluster_corr = 0.5774354083429752
cluster_cap_base = 0.2951383012666381
cluster_cap_mom = 0.9533409301422875
cluster_cap_sent = 0.3426423309670472
min_confirm = 0
conv_k = 0.24191256910535563
cat_stop = 0.0
lock_trigger = 0.0
lock_trail = 0.2827115799057825
dd_daily = true
pyr_trigger = 0.0
pyr_boost = 1.2766016760057786
harvest_loss = 0.0
eq_curve_ma = 100
eq_curve_cut = 0.7119706225763556
fast_entry = true
fast_breakout = 20
fast_relvol = 1.0800646390291277
fast_w = 0.05801633213581177
fast_max = 2
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.369244172447335
min_trade_frac = 0.015269171139374716
```

Membro ensemble 4:
```toml
top_n = 11
rebalance_days = 5
hold_buffer = 1.9327219809321037
w_mom_12_1 = 0.607629653497694
w_mom_6 = 1.028006441354599
w_mom_3 = 0.867530173405002
w_rev_1m = -0.230663826161155
w_quality = 0.16759252062004948
w_low_vol = 0.29256869518946005
w_model = 0.9142670164639625
w_ind = 1.4495050306666917
w_high = 0.30585259701707423
trend_filter = true
min_score = 0.09035702039031102
vol_power = 0.6182707837662412
score_power = 0.23711653868628668
max_weight = 0.2746107660535778
target_vol = 0.3919943642051058
max_exposure = 1.0
use_regime = true
exp_neutral = 0.8700511058846031
exp_risk_off = 0.12104737083248872
exp_crisis = 0.12104737083248872
regime_trigger = false
atr_stop_mult = 6.925019003065183
dd_brake = 0.0
safe_haven = true
safe_haven_max = 0.3822706945532932
regime_slow = true
core_fill = 0.30539647120135976
core_weight = 0.26204701549661896
resize_held = true
tax_hold = 0.0
cluster_corr = 1.0
cluster_cap_base = 0.6185782797842845
cluster_cap_mom = 0.4729643578824221
cluster_cap_sent = 0.6883669757722612
min_confirm = 6
conv_k = 1.8871565645154142
cat_stop = 0.423978860207637
lock_trigger = 0.0
lock_trail = 0.36211454743927096
dd_daily = false
pyr_trigger = 0.0
pyr_boost = 1.433576036106111
harvest_loss = 0.0
eq_curve_ma = 50
eq_curve_cut = 0.3858556339986495
fast_entry = true
fast_breakout = 20
fast_relvol = 1.9850958266463459
fast_w = 0.10030971540283323
fast_max = 3
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.8579599158289588
min_trade_frac = 0.06606305574036046
```

Membro ensemble 5:
```toml
top_n = 7
rebalance_days = 10
hold_buffer = 3.4129892325770874
w_mom_12_1 = 0.9805738188415174
w_mom_6 = 0.9297305770446181
w_mom_3 = 0.5969402887602147
w_rev_1m = -0.4256347337936841
w_quality = 0.2599871302513892
w_low_vol = 0.14256503583145375
w_model = 0.9009196216754275
w_ind = 0.0
w_high = 0.9616527819323282
trend_filter = false
min_score = -0.02706571725323581
vol_power = 0.9680764039365278
score_power = 0.4472364974616283
max_weight = 0.25076089292884546
target_vol = 0.33912207314358445
max_exposure = 1.0
use_regime = true
exp_neutral = 0.8490728894130037
exp_risk_off = 0.017129101221370745
exp_crisis = 0.017129101221370745
regime_trigger = true
atr_stop_mult = 4.065177536584169
dd_brake = 0.0
safe_haven = true
safe_haven_max = 0.7315597672380623
regime_slow = false
core_fill = 0.5012761643108974
core_weight = 0.0
resize_held = true
tax_hold = 2.97910129886823
cluster_corr = 0.5099521194337029
cluster_cap_base = 0.3399848407722627
cluster_cap_mom = 0.8645786216418054
cluster_cap_sent = 0.1616162847136411
min_confirm = 5
conv_k = 0.0
cat_stop = 0.4435119417864636
lock_trigger = 1.0409123439733559
lock_trail = 0.383946188864292
dd_daily = false
pyr_trigger = 0.15396661356875085
pyr_boost = 0.6361189682556008
harvest_loss = 0.0
eq_curve_ma = 0
eq_curve_cut = 0.6611470778558866
fast_entry = false
fast_breakout = 20
fast_relvol = 1.6766516266166598
fast_w = 0.08346128674405442
fast_max = 1
crash_guard = true
crash_drop = 0.12
crash_vix = 99.0
crash_expo = 0.2
rel_lookback = 0
rel_core = 0.4403456548607574
min_trade_frac = 0.09098265904309372
```
