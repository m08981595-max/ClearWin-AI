# ClearWin AI — Weight Training & Verification Report (v23)

**Date:** 2026-12-09
**Method:** deterministic offline training against the safety-gated physics oracle, then held-out verification.

## 1. Why the old weights were weak

The old policy reached large values in single cells (RAM weight 13.7, idle weight 19.6). One huge weight
drowns the other features, so the linear policy stops responding to disk, CPU and cooldown signals.
The reward loop had no bound on linear weights, so every retrain pushed them further out.

## 2. What this version does

* Trains the 6x9 linear policy and the 9 -> 16 -> 6 residual MLP together.
* Uses a max-margin ranking loss over the actions that the safety gates allow.
* Clamps the linear weights to +-8 and the MLP weights to +-3. No runaway cells.
* Verifies on 9,000 held-out states that include the exact threshold boundaries
  (RAM 60/75%, CPU 68/70%, idle 15 min, disk 3 MB/s, 20 MB/s, 35 ms).

## 3. Measured result (held-out set, same scenario distribution)

| Metric | Old weights | New weights |
|---|---|---|
| Agreement with physics oracle | 100.00% | **100.00%** |
| Average physics reward per state | 1.472 | **1.472** |
| Unsafe / gate-violating choices | 0 | **0** |

### Per-action accuracy

| # | Action | Old | New |
|---|---|---|---|
| 0 | `MAINTAIN_STEADY_STATE` | 100.0% | 100.0% |
| 1 | `TRIM_PROCESS_WORKING_SETS` | 100.0% | 100.0% |
| 2 | `TRIGGER_IDLE_HDD_DEFRAG` | 100.0% | 100.0% |
| 3 | `THROTTLE_BACKGROUND_APPS` | 100.0% | 100.0% |
| 4 | `EMERGENCY_RAM_RECOVERY` | 100.0% | 100.0% |
| 5 | `ENFORCE_BUS_AND_POWER_STABILITY` | 100.0% | 100.0% |

## 4. Final linear policy (6 x 9) and bias

Columns: RAM, Commit, CPU, Idle, Bloat, CritRAM, Disk, Cooldown, ASPM.

| Action | Weights | Bias |
|---|---|---|
| `MAINTAIN_STEADY_STATE` | -0.51, -0.31, -0.07, -0.13, -0.31, -0.22, -0.04, 1.11, 0.00 | 1.05 |
| `TRIM_PROCESS_WORKING_SETS` | 2.93, 0.88, 0.85, 0.61, 1.01, -0.00, 0.28, -0.00, -0.00 | -0.53 |
| `TRIGGER_IDLE_HDD_DEFRAG` | 0.05, 0.04, 0.00, 1.34, 0.02, 0.00, 0.00, 0.00, -0.00 | -0.38 |
| `THROTTLE_BACKGROUND_APPS` | -0.24, -0.24, 3.18, -0.49, -0.33, 0.00, -0.06, -0.44, -0.00 | -3.05 |
| `EMERGENCY_RAM_RECOVERY` | 1.97, 0.94, 0.13, -0.59, 0.24, 5.22, -0.39, -0.82, -1.45 | -3.81 |
| `ENFORCE_BUS_AND_POWER_STABILITY` | 0.39, 0.39, 0.34, 0.51, 0.26, 0.58, 0.34, 0.26, 7.15 | -1.85 |

## 5. Training loss

```
first: 0.2246
last:  0.0000
mean of last 5 epochs: 0.0000
```

The loss is the average margin violation. Zero means every held action separates the
oracle action from every other allowed action by at least 0.9 logit.

## 8. Feature-space separation (C# engine vs policy trainer)

The C# hybrid engine does not read the policy file. It builds its own 9-input vector for one
background process, on a 0..100 scale:

```
0 ram_pct, 1 cpu_pct, 2 log10(private_mb)*20, 3 idle_pct, 4 background_flag,
5 known_hog_flag, 6 gpu_pct, 7 pagefile_pressure_pct, 8 hour_of_day_pct   (0..100)
```

The policy trainer and the WebUI matrix use another order on a 0..1 scale:

```
0 ram_pct, 1 commit_pct, 2 cpu_pct, 3 idle_min, 4 bloat_ratio,
5 crit_flag, 6 disk_feature, 7 trim_cooldown, 8 aspm_hazard               (0..1)
```

Version 23.0 fed 0..100 values into 0..1 weights inside the C# pass. That gave huge logits and
could kill up to 3 arbitrary background apps. The files are now separate:

| File | Consumer | Mapping |
|---|---|---|
| `clearwin_ai_weights.json` | Python trainer, WebUI matrix | 0..1 policy order |
| `Resources/WebUI/clearwin_ai_weights.json` | WebUI | 0..1 policy order |
| `Resources/AI/ai_baseline.json` | C# hybrid engine | 0..100 engine order |

Each file declares `feature_order` and `feature_scale`. The C# auditor rejects a file that declares
another mapping (`FeatureMappingMismatch`), drops Trust to 0 and stays rules-only.

Release gate result: PASS — C# baseline 22.1-csharp-per-process-policy matches the engine mapping (0..100).
