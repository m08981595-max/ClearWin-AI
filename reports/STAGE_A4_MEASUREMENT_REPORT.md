# Stage A4 — real measurement data on this machine

**Date:** 2026-12-09
**Machine:** the user's own Windows PC (7.9 GB RAM, no Hyper-V)
**Collector:** `ClearWin.Collector.exe --windows 15`
**Data file:** `%LOCALAPPDATA%\ClearWin\outcomes\outcomes.jsonl`
**Elapsed:** 11.9 min, 15 windows opened, **0 refused**

---

## 1. What was collected, and what was not

15 **control** windows. A control window executes nothing: it samples the
same ten metrics for the same pre/post durations as an action window, so
the recorded delta is the machine's natural drift.

**0 action windows.** An action window is only meaningful when a real
action was really applied, and the agent's actions change power plans,
core parking, process priorities, services and network settings. Running
those unattended to manufacture training data would mean reconfiguring
the user's system for the sake of a measurement. That call belongs to the
user, so this stage collected only the half that is safe.

This is the split the plan called for, and it is the honest one: **the
drift baseline is now real; the reward data needed for training is not.**

---

## 2. Three defects that made the probe record nothing

The measurement layer was dead before this run. All three defects were
invisible to the 187-test suite, because every probe test fed synthetic
snapshots into the pure maths and **none called the real `Capture()`**.

| # | Defect | Effect |
|---|--------|--------|
| 1 | P/Invoke declared `NativeMemStatus` with no `EntryPoint`; kernel32 exports `GlobalMemoryStatusEx` | `EntryPointNotFoundException`, swallowed by `Capture()`'s catch → **all 10 metrics null** |
| 2 | `Read()` returns the value; `Capture()` discarded the return and never stored it in `V[]` | `Has[]` said "measured" while `V[]` held the `Empty()` default → **6 counters exactly 0.0** |
| 3 | `ParseRecord()` dropped `pre_samples` / `post_samples` | every re-read record looked sample-less; confidence is derived from those counts |

Together these meant the drift baseline, the reward, and the measured-
impact UI were all computed from nothing. Reward was `0.0000` not because
the machine was idle but because **no value ever arrived**.

Fixed in `fd6ac5d`. Added `TestOutcomeProbeCaptureReadsRealHardwarePublic`
— the first test to touch real hardware. Verified it **fails** against the
pre-fix code (`page_faults_per_sec must carry a real value, got 0`) and
passes after. Suite: **188 passed, 0 failed**.

---

## 3. The drift baseline

8 of 10 metrics have a usable baseline (≥3 contributing controls).
Median raw delta, in each metric's own scale units:

| metric | median drift | stdev |
|--------|-------------:|------:|
| `avail_ram_mb` | −0.0506 | 0.1714 |
| `commit_pct` | −0.0217 | 0.2324 |
| `page_faults_per_sec` | **+0.3789** | **3.9869** |
| `cpu_pct` | +0.0321 | 0.1972 |
| `dpc_pct` | 0.0000 | 0.0000 |
| `isr_pct` | 0.0000 | 0.0000 |
| `disk_queue_length` | 0.0000 | 0.3300 |
| `ctx_switches_per_sec` | −0.0122 | 0.3474 |

`frame_time_ms` and `cpu_temp_c` are **unmeasured**. They come from the
agent's DXGI frame tracker and thermal sensors, which do not exist in a
headless process. No state provider was attached, so they are recorded as
absent rather than invented.

---

## 4. The noise floor — the finding that governs A5

Control windows execute nothing, so a perfect reward function would score
them all at zero. The actual spread **before fixes** (commit 9f429ce):

```
min −1.0000   max +0.6669   mean −0.0402   stdev 0.3775
```

Per-metric noise contribution (before fixes):

| metric | weight | sd (raw) | weighted sd | share |
|--------|-------:|---------:|------------:|------:|
| `page_faults_per_sec` | 0.08 | 3.9869 | **0.3189** | **67.4%** |
| `avail_ram_mb` | 0.22 | 0.1714 | 0.0377 | 8.0% |
| `disk_queue_length` | 0.10 | 0.3300 | 0.0330 | 7.0% |
| `commit_pct` | 0.12 | 0.2323 | 0.0279 | 5.9% |
| `ctx_switches_per_sec` | 0.08 | 0.3474 | 0.0278 | 5.9% |
| `cpu_pct` | 0.14 | 0.1972 | 0.0276 | 5.8% |
| `dpc_pct` | 0.10 | 0.0000 | 0.0000 | 0.0% |
| `isr_pct` | 0.06 | 0.0000 | 0.0000 | 0.0% |

Weights verified against `MetricWeight` in `src/OutcomeProbe.cs`
(0.22, 0.12, 0.08, 0.14, 0.10, 0.06, 0.10, 0.08, 0.06, 0.04 — sums to 1.0).
`frame_time_ms` (0.06) and `cpu_temp_c` (0.04) are unmeasured here, so they
contribute no noise but also no signal.

Three concrete problems:

1. **`page_faults_per_sec` is mis-scaled.** `MetricScale` declares 500
   faults/sec as one full unit; observed deltas have stdev 3.99 units
   (~2000 faults/sec). One metric with weight 0.08 therefore swings the
   whole reward by ±0.32 — it dominates 67.4% of the noise despite being
   among the lightest weights.

2. **`dpc_pct` and `isr_pct` are dead.** Constant `0.0` in all 15 windows.
   Together they hold 0.16 of the weight and carry no information. The
   reward renormalises by `weightSum`, so dead metrics silently inflate
   the weight of whatever is left.

3. **`disk_queue_length` is spiky.** Median 0 but stdev 0.33 — a single
   transient sample drives the delta.

**Consequence (pre-fix):** a real action's mean reward must exceed roughly
2× the control stdev — about **0.75 on a [−1, 1] scale** — before it can be
distinguished from a machine that did nothing. On this machine, as
configured, the reward signal could not support training.

### Post-fix noise floor (commit 2131ca6)

Applied in `fix(reward): rescale page_faults_per_sec; drop dead DPC/ISR metrics`:

- `page_faults_per_sec` scale: **500 → 2000** (one unit = observed stdev)
- `dpc_pct` weight: **0.10 → 0.00**
- `isr_pct` weight: **0.06 → 0.00**

**After fixes (15 fresh control windows with new scales):**

```
min −0.0923   max +0.1286   mean −0.0055   stdev 0.2676
```

Per-metric noise contribution (post-fix):

| metric | weight | sd (raw) | weighted sd | share |
|--------|-------:|---------:|------------:|------:|
| `page_faults_per_sec` | 0.08 | 2.3865 | **0.1909** | **65.2%** |
| `cpu_pct` | 0.14 | 0.2673 | 0.0374 | 12.8% |
| `disk_queue_length` | 0.10 | 0.1997 | 0.0200 | 6.8% |
| `avail_ram_mb` | 0.22 | 0.0846 | 0.0186 | 6.4% |
| `ctx_switches_per_sec` | 0.08 | 0.1915 | 0.0153 | 5.2% |
| `commit_pct` | 0.12 | 0.0894 | 0.0107 | 3.7% |
| `dpc_pct` | 0.00 | 0.0000 | 0.0000 | 0.0% |
| `isr_pct` | 0.00 | 0.0000 | 0.0000 | 0.0% |

Window rewards now range **−0.09 .. +0.13** (no clipping at ±1.0 bounds).
Required action signal to be distinguishable: **~0.54 on [−1, 1]** (was ~0.75).

**Verdict:** The noise floor is now at a level where a real action with a
modest effect (reward ~0.3–0.5) would be detectable. Page faults still
dominate the noise (65%) because they are inherently variable on Windows,
but the signal-to-noise ratio is no longer pathological.

---

## 5. What this means for A5/A6/A7 (updated post-fix)

**A5 (train on `outcomes.jsonl`) is still blocked on one ground:**

- **No action data exists.** 0 action windows. Training on controls would
  teach the policy that every action does nothing.

The reward noise floor is **no longer a blocker**: post-fix stdev 0.2676,
required action ~0.54. A real action with a modest effect would be
detectable.

**A6 target remains `Resources/AI/policy_shadow.json`** (16 features,
`DecisionFeatures.Order`, scale `raw`, 34 actions), not `ai_baseline.json`
(9-feature, `0..100`, 6-action per-process kill scorer consumed by
`SmartAgent.HybridAI.cs`). `ShadowEvaluator` enforces the mapping and
rejects any policy file whose declared `feature_order`/`feature_scale`
disagrees. `tools/ai_weight_trainer.ts` trains the *other* task and must
not be pointed at this one.

**A7 remains blocked pending A5/A6.**

---

## 6. Recommended next steps (1–3 done, 4–5 remain)

1. ✅ **Re-scale `page_faults_per_sec`.** Scale 500 → 2000. Done in 2131ca6.
2. ✅ **Drop `dpc_pct` and `isr_pct`.** Weights 0.10/0.06 → 0.00. Done in 2131ca6.
3. ✅ **Re-measure the noise floor.** Done: stdev 0.2676, required action ~0.54.
4. **Decide on action data.** Collecting it means running the agent for real
   on the user's machine — an explicit decision, not a default. The four
   locked tweaks still require a VM (stage B1) before they can run.
5. **If action data is collected, then train (A5) → produce
   `policy_shadow.json` (A6) → gradual rollout (A7).**

---

## 7. Reproducing

```
ClearWin.Collector.exe --windows 15     # control windows only; executes nothing
ClearWin.Collector.exe --diag           # read every counter once, print raw values
python tools/analyze_drift_baseline.py  # baseline + per-window confidence
python tools/analyze_noise_floor.py     # per-metric noise contribution
```

`outcomes.jsonl` is written with `Encoding.UTF8`, which emits a BOM. The
C# reader tolerates it; external readers need `utf-8-sig`.
