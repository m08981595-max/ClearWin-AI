# Module naming audit — ClearWin v2.7.7

**Date:** 2026-12-09
**Method:** read each module's actual algorithm, then trace every call site in `src/`.
**Rule applied:** a module is named for what it computes, not for what it is marketed as. A module that has never produced a decision is dead code, not a heuristic, and is deleted rather than renamed.

## Verdicts

| Module (before) | What it actually does | Called from | Verdict |
|---|---|---|---|
| `SmartAgent.MetaLearning.cs` | Per-profile success counter with an EMA. `RecordMetaOutcome` is the only writer and has **no caller anywhere in `src/`**, so `_metaProfiles` stays empty, `GetMetaRecommendation()` always returns `null`, and the decision branch in `AnalyzeAndDecide` never fires. | init + a dead branch | **DELETED** (225 lines) |
| `SmartAgent.CausalAI.cs` | `BuildCausalChain` walks a fixed `if/else` table from a symptom to hand-written candidate causes. `EvaluateCausalRule` is a `switch` over threshold comparisons (`CpuAbove`, `RamAbove`, `TempAbove`, …). No intervention, no counterfactual, no do-calculus. `LearnCausalOutcome`, which would update the confidence counters, also has no caller, so the confidence values never move from their hardcoded defaults. | tick loop, pretrain, tests | Renamed → **`SmartAgent.CauseRules.cs`** |
| `SmartAgent.WorldModel.cs` | Named nodes (CPU, RAM, services, processes) with weighted edges, a per-process CPU/RAM history and a correlation matrix over those series. It describes the machine; it does not predict how the machine responds to an action. | tick loop, UI node/edge counts, tests | Renamed → **`SmartAgent.SystemGraph.cs`** |
| `SmartAgent.DigitalTwin.cs` | `CalculateSimulatedBenefit` / `CalculateSimulatedRisk` are weighted sums over predicted deltas; `ShouldExecuteSimulation` is three threshold comparisons. Nothing is simulated. Its `PredictGameFPS` was a hardcoded tier table multiplied by three hand-written factors, recommended graphics settings from the result, and had no caller. | thermal decision path, tests | Renamed → **`SmartAgent.ImpactEstimate.cs`**; FPS predictor **DELETED** |
| `SmartAgent.PerformanceDNA.cs` | `CollectDNASample` appends samples, `RebuildDNAProfile` buckets them by hour of day, and dictionaries count application frequency and average FPS/CPU/temperature. Descriptive statistics; no encoding or signature. | tick loop | Renamed → **`SmartAgent.UsageStats.cs`** |
| `SmartAgent.SeasonalLearning.cs` | A day-of-week × hour-of-day bucket map. "Seasonal" implies multi-month patterns; the real resolution is a weekly routine. | tick loop | Renamed → **`SmartAgent.TimeOfDay.cs`** |

## What was not renamed

Public method and type names (`GetWorldModelNodeCount`, `DigitalTwinResult`, `PerformanceDNAProfile`, `CollectDNASample`, `RunCausalAnalysis`, …) are unchanged. They are referenced from `MainWindow.AI.cs`, `UnitTests.cs` and the WebUI, and renaming them would trade a documentation problem for a regression risk with no functional gain. The file names and the header of each file now state plainly what the code computes, and each header names the old name so the history is not lost.

## What this audit did not do

It did not judge whether the surviving heuristics are *useful* — only whether they are honestly named and actually reachable. That is a separate question, and the answer requires the measured outcomes from `outcomes.jsonl`.

## Verification

`dotnet build ClearWin.sln -c Release` → 0 warnings, 0 errors.
`bin/tests/Release/ClearWinTests.exe` → **185 passed, 0 failed, 185 total**.
