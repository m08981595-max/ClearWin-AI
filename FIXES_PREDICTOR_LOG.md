# FIXES_PREDICTOR_LOG.md — UPGRADE ITEM #1: GRU Time-Series Predictor (PREDICTOR-V1)

**Date / التاريخ:** 2026-12-10
**Scope / النطاق:** ملفات جديدة فقط (لا تعديل على أي ملف قائم) — New files only (zero edits to existing files).
**Status / الحالة:** جاهز ليقوم الليد بالتركيب والبناء — Ready for the lead to compile & wire.

---

## EN — What was built

### Files created (exclusive write scope)

1. `src\TimeSeriesPredictor.cs` — the pure GRU engine. Sealed, no SmartAgent
   dependency, fully unit-testable standalone. Only `System` / `System.IO` /
   `System.Globalization` / `System.Text` (+ `CWLog` best-effort logging wrapped
   in try/catch).
2. `src\SmartAgent.PredictiveIntegration.cs` — `public partial class SmartAgent`
   addition: 30-tick ring buffer of enriched features, 5s prediction cadence,
   online learning from realized 60s/180s futures, 5-minute auto-save, public
   read-only UI properties. ADVISORY ONLY — it never triggers actions and never
   touches power/registry/processes.
3. `src\TimeSeriesPredictorTests.cs` — self-contained test suite, entry point
   `TimeSeriesPredictorTests.RunAll()`.
4. `FIXES_PREDICTOR_LOG.md` — this log.

### Architecture

**GRU cell (standard):** `z=σ(Wz·x+Uz·h+bz)`, `r=σ(Wr·x+Ur·h+br)`,
`n=tanh(Wn·x+Un·(r⊙h)+bn)`, `h'=(1−z)⊙n+z⊙h`. Weights are flattened `double[]`
arrays (house style, same as `MLNeuralNetwork`), He-style uniform init
(`uniform(-1,1)*sqrt(2/fanIn)`), fully deterministic from the ctor seed.

**Head:** linear `hiddenDim→4` outputs (Ram60s, Ram180s, Cpu60s, Temp60s),
reported through `sigmoid×100` (percent scale). `ExhaustionScore` = max of the
normalized predicted pressures clamped to 0..1 (RAM: max(60,180)/100, CPU:
/100, temp mapped 50°C→0, 90°C→1).

**Normalization:** internal online z-score per feature (running mean/std/count,
Welford-style like `RunningNormalizer`, std floor 0.01, z clamp ±3). Feature
ranges are never assumed; constant/zero-variance features normalize to 0, never
NaN. The newest row of each window is folded in as one observation per call
(cadence-controlled), matching the house `Observe`-once contract.

**Learning:** `ObserveAndLearn(window, actualFuture4)` runs BPTT through the
full 30-step sequence with plain online SGD, lr = 0.005, per-element gradient
clip ±1.0. Loss is percent-scale MSE over the *available* (finite) targets —
NaN entries in `actualFuture4` are skipped, so the 60s mark can train with a
partial future `{Ram, NaN, Cpu, Temp}` and the 180s mark with the full four.
The ±1 clip makes early steps well-conditioned sign-SGD, which is what keeps
lr=0.005 stable on 0..100 targets.

**Warm-start:** `SeedSyntheticTraining(scenarios, epochs=80)` deterministically
trains on synthetic trajectories — RAM linear ramps (~40→90%), sudden
process-kill drops, CPU spikes/plateaus, thermal rises, idle plateaus (5
families cycled by index, Fisher-Yates shuffled each epoch from the seeded
RNG). Predictions therefore work from minute one on a fresh install.

**Persistence:** `Save(path)` writes a versioned text file
(`#V1|inputDim|hiddenDim|seqLen|paramCount`, then `T|` training state, `N|`
normalizer stats, then one `W|` line per weight, invariant "R" round-trip
format) plus a SHA256 `.sha` sidecar, temp+replace write. `Load(path)`
**FAILS CLOSED**: missing sidecar, checksum mismatch, dimension mismatch or any
parse error → returns `false`, keeps defaults, logs via `CWLog.Warn` — per the
REVIEW_V2_DATA_PERSISTENCE recommendation. Loaded state is committed only after
a full successful parse into temporaries.

**Thread safety:** every public entry point (`Predict`, `ObserveAndLearn`,
`EvaluateLoss`, `SeedSyntheticTraining`, `Save`, `Load`, property getters)
takes the instance lock; scratch buffers are only touched under it.

**Naming note (important for the lead):** `ClearWin.PredictionResult` already
exists as a *class* in `AgentModels.cs`. The GRU result is therefore a **nested
struct**: `TimeSeriesPredictor.PredictionResult` with fields
`Ram60s, Ram180s, Cpu60s, Temp60s, ExhaustionScore, IsConfident`. Usage:
`TimeSeriesPredictor.PredictionResult r = predictor.Predict(window);`

### Real param count (budget check)

For `inputDim=28, hiddenDim=24`: GRU = 3×(28×24 + 24×24 + 24) = 3×1272 = **3816**;
head = 24×4 + 4 = **100**; **total = 3916 params** (`ParamCount` property returns
this; test 2 asserts the formula). Memory footprint ≈ 31 KB for weights +
gradients + BPTT activations — negligible.

### Contract compliance (Agent B — ProcessFeatureCollector.cs)

The integration partial consumes the contract **symbolically only**:
`ProcessFeatureCollector.EnrichedFeatureCount` (ring width + predictor
inputDim) and `ProcessFeatureCollector.Collect(state)` (per-tick vector).
Nothing hardcodes 18 or 28. If `Collect` returns a vector whose length ≠
`EnrichedFeatureCount`, the tick is skipped defensively; non-finite entries are
zeroed before entering the ring.

### Integration behavior (SmartAgent.PredictiveIntegration.cs)

- Ring buffer `double[30, EnrichedFeatureCount]` + fill counter; snapshot
  (oldest→newest) taken every ~5s once full.
- Pending-observation queue: each predicted window is revisited at its 60s and
  180s marks; the realized RAM/CPU/temp are read from the live `SystemState`
  and fed to `ObserveAndLearn`. Entries pruned after 210s, hard cap 96.
- Checkpoint path: `_dataDir` when set (test-sandbox aware), else
  `%LOCALAPPDATA%\ClearWin\agent\ts_predictor.dat` (mirrors `MLModelFilePath`).
  Loaded if present and checksum-valid; otherwise fresh + synthetic warm-start.
- Auto-save every ~5 min; plus `PersistPredictiveModel()` for Stop.
- One INFO log line (edge-triggered, re-arms below threshold) when
  `ExhaustionRiskScore` crosses 0.7: category `"Predictor"`, via the existing
  `AddLog` — decision layer/UI can surface it later.
- **Zero-risk wrapper:** any exception in the tick hook sets a sticky
  `_tsDisabled`, logs once (`AddLog("ERROR", "Predictor", …)` + `CWLog.Error`),
  and the app continues unaffected.

### Public surface for the lead / UI

```csharp
agent.RunPredictiveIntegration(state);   // call once per tick (the one-line wiring)
agent.PersistPredictiveModel();          // call from SmartAgent.Stop() (recommended)

agent.PredictedRam60s;        // double, % (0 until first prediction)
agent.PredictedRam180s;       // double, %
agent.PredictedCpu60s;        // double, %
agent.PredictedTemp60s;       // double, °C
agent.ExhaustionRiskScore;    // double, 0..1
agent.PredictorReady;         // bool
agent.PredictorParamCount;    // int (0 before init)
agent.PredictorIsTrained;     // bool
agent.GetPredictorFilePath(); // string
```

### What the lead must wire / build notes

1. **One-line tick wiring:** call `RunPredictiveIntegration(state)` from the
   existing tick loop (SmartAgent.cs — NOT edited by this task).
2. **Stop hook:** add `PersistPredictiveModel();` inside `SmartAgent.Stop()`
   (line ~7729) so the last session's learning is saved. Optional but
   recommended; the 5-min auto-save covers long runs.
3. **Build order:** `SmartAgent.PredictiveIntegration.cs` references
   `ProcessFeatureCollector` (Agent B's file). Both must land before the
   solution compiles.
4. **csproj:** both `ClearWin.csproj` and `ClearWin.Tests.csproj` use default
   globbing, so the three new src files are picked up automatically. To keep
   the test suite out of the shipping exe, add
   `<Compile Remove="src\TimeSeriesPredictorTests.cs" />` to `ClearWin.csproj`
   (same pattern as the existing `UnitTests.cs` / `NeuralNetworkTest.cs`
   removals). Optionally call `TimeSeriesPredictorTests.RunAll()` from the
   test runner entry point.
5. **Tunables if test 3 (ramp tracking) needs more fit:** raise
   `SEED_EPOCHS` (currently 80) or `TsSeedScenarios` (currently 40) in
   `TimeSeriesPredictor.cs` / `SmartAgent.PredictiveIntegration.cs`. Runtime
   scales linearly (~1–3 s per 1000 BPTT steps at 28/24/30).

### Tests (entry point: `TimeSeriesPredictorTests.RunAll()`)

Prints `V TimeSeries: <name> <ms>` per test, throws on first failure, ends with
`TimeSeries: 8/8 passed in <ms> ms`. Target total runtime < ~60 s.

1. `DeterministicInit` — same seed → bit-identical predictions; different seed
   differs.
2. `ParamCountFormula` — `ParamCount == 3*(D*H + H*H + H) + H*4 + 4` for
   28/24/30 (= 3916) and for 6/8/10.
3. `SyntheticWarmStartTracksRamp` — after `SeedSyntheticTraining(40)`, a
   held-out noise-free RAM ramp (endpoint 88%) is tracked within ±12
   percentage points at the 60s horizon; `ExhaustionScore` is monotonic across
   ramp endpoints 70/80/90 (tol 0.02) and ≥ 0.5 for the 90% ramp.
4. `OnlineLearningReducesLoss` — 120× `ObserveAndLearn` on a repeated pattern
   strictly reduces `EvaluateLoss`.
5. `SaveLoadRoundTrip` — Save→Load (into a different-seed instance)→Predict
   identical within 1e-9, `IsTrained` preserved.
6. `CorruptedChecksumFailsClosed` — corrupted `.sha` and missing `.sha` both
   make `Load` return false without throwing; instance stays untrained; the
   original predictor remains usable.
7. `ZeroVarianceSafety` — all-constant and all-zero feature windows produce
   finite predictions before and after learning.
8. `ThreadSafetySmoke` — 4 threads × 500 mixed `Predict`/`ObserveAndLearn`
   calls: no exceptions, all outputs finite.

---

## AR — ماذا تم بناؤه (بالعربي)

### الملفات المنشأة (نطاق الكتابة الحصري — لم يُعدَّل أي ملف موجود)

1. `src\TimeSeriesPredictor.cs` — محرك GRU النقي: sealed، بدون أي اعتماد على
   SmartAgent، قابل للاختبار وحدياً بشكل مستقل. يستخدم فقط `System` و`IO`
   و`Globalization` و`Text` (بالإضافة إلى CWLog للتسجيل بحماية try/catch).
2. `src\SmartAgent.PredictiveIntegration.cs` — ملف `partial` جديد لصنف
   SmartAgent يضيف: buffer حلقي لآخر 30 نبضة من الخصائص المُثراة، وتيرة تنبؤ
   كل ~5 ثوانٍ، تعلماً عبر الاتصال من المستقبل الحقيقي عند 60/180 ثانية، وحفظاً
   تلقائياً كل ~5 دقائق، وخصائص عامة للقراءة فقط للواجهة. **إرشادي فقط**:
   لا يفعّل أي إجراء ولا يلمس الطاقة أو السجل أو العمليات إطلاقاً.
3. `src\TimeSeriesPredictorTests.cs` — حزمة اختبارات ذاتية الاحتواء، نقطة
   الدخول `TimeSeriesPredictorTests.RunAll()`.
4. `FIXES_PREDICTOR_LOG.md` — هذا السجل.

### المعمارية

خلية GRU القياسية: البوابة `z` للإدماج، والبوابة `r` للنسيان، والمرشح `n`
بتنشط tanh، والدمج `h'=(1−z)⊙n+z⊙h`. الأوزان مصفوفات `double[]` مسطّحة على
أسلوب البيت (مثل `MLNeuralNetwork`)، تهيئة He موحّدة، وحتمية كاملة من البذرة.

رأس خطي من 24 إلى 4 مخرجات (RAM عند 60 و180 ثانية، CPU عند 60، الحرارة عند
60) عبر sigmoid×100 بمقياس نسبة مئوية. `ExhaustionScore` هو أقصى ضغط متوقع
مُطبَّع بين 0 و1.

التطبيع: z-score داخلي عبر الاتصال لكل خاصية (متوسط/انحراف معياري جارٍ مع عدد
الملاحظات، مثل `RunningNormalizer`، أرضية انحراف 0.01، قص عند ±3) — بدون أي
افتراض عن مدى الخصائص؛ الخصائص الثابتة/صفر التباين تُطبَّع إلى صفر بلا NaN.

التعلم: `ObserveAndLearn` تنفّذ BPTT عبر التسلسل كاملاً مع SGD عبر الاتصال
(معدل تعلم 0.005، قص تدرّج ±1.0 لكل عنصر). الخسارة MSE بمقياس النسبة المئوية
على المستقبلات المتوفرة فقط — قيم NaN في `actualFuture4` تُتجاهل، فيمكن تدريب
علامة الـ60 ثانية بمستقبل جزئي وعلامة الـ180 بالمستقبل الكامل.

التسخين الأولي: `SeedSyntheticTraining` يدرّب حتمياً على مسارات اصطناعية
(انحرافات RAM خطية ~40→90%، هبوط قتل عملية مفاجئ، قمم/هضبات CPU، ارتفاع
حراري، هضبات خمول) — لتعمل التنبؤات من الدقيقة الأولى على تثبيت جديد.

الحفظ: صيغة نصية مُصدَّرة (`#V1|...`) + ملف جانبى SHA256 (`.sha`). **الفشل
المغلق**: أي غياب أو عدم تطابق في البصمة أو تعارض أبعاد أو خطأ تحليل ⇒
`Load` تُرجع false وتُبقي الافتراضات وتسجّل تحذيراً — تنفيذاً لتوصية مراجعة
استمرارية البيانات.

أمان الخيوط: كل نقطة دخول عامة تحت قفل النسخة؛ الـ buffer المساعدة لا تُمسّ
إلا تحته.

**ملاحظة تسمية مهمة:** الصنف `PredictionResult` معرّف مسبقاً في
`AgentModels.cs`، لذا نتيجة GRU **struct متداخل**:
`TimeSeriesPredictor.PredictionResult`.

### عدد المعاملات الفعلي (فحص الميزانية)

لـ `inputDim=28، hiddenDim=24`: شبكة GRU = 3×(672+576+24) = **3816**، والرأس
= 96+4 = **100**، والمجموع = **3916 معامل** (~31 KB للذاكرة) — أقل من تقدير
الميزانية ~4K.

### امتثال العقد (الوكيل ب — ProcessFeatureCollector.cs)

ملف التكامل يستهلك العقد **رمزياً فقط**: `EnrichedFeatureCount` (عرض الحلقة
وبعد مدخل المنبئ) و`Collect(state)` (متجه النبضة). لا شيء يثبّت 18 أو 28.
أي طول غير مطابق للحلقة يُتجاوز دفاعياً، والقيم غير المنتهية تُصفَّر.

### ما يجب على الليد ربطه

1. سطر واحد في حلقة النبض: `RunPredictiveIntegration(state)`.
2. يُستحسن: `PersistPredictiveModel()` داخل `SmartAgent.Stop()`.
3. ترتيب البناء: يجب وجود ملف الوكيل ب قبل الترجمة.
4. في `ClearWin.csproj` أضف `<Compile Remove="src\TimeSeriesPredictorTests.cs" />`
   لإبقاء الاختبارات خارج التطبيق shipping (نفس نمط UnitTests.cs).
5. مقابض ضبط إن لزم: `SEED_EPOCHS` (حالياً 80) و`TsSeedScenarios` (حالياً 40).

### الاختبارات (8 اختبارات، الهدف < ~60 ثانية إجمالاً)

الحتمية من البذرة، صيغة عدد المعاملات، تتبّع انحراف RAM محجوب ضمن ±12 نقطة
نسبئية مع رتابة `ExhaustionScore`، انخفاض الخسارة بعد 120 خطوة تعلم، تطابق
Save→Load ضمن 1e-9، الفشل المغلق عند تلف `.sha`، أمان التباين الصفري، ودخان
أمان الخيوط (4 خيوط × 500 نداء).

---

*End of PREDICTOR-V1 log. No existing files were modified; no builds or git
operations were run (per task constraints).*
