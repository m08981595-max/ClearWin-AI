# FIXES_FEATURES_LOG.md — UPGRADE ITEM #2: Process-Level Feature Enrichment (PROCFEATURES-V1)

**التاريخ / Date:** 2026-12-10 · **الوكيل / Agent:** dev-features · **الوسم / Tag:** `PROCFEATURES-V1`
**النطاق الحصري / Exclusive write scope (3 new files only — no existing file was edited):**
1. `src\ProcessFeatureCollector.cs` — the self-contained collector
2. `src\ProcessFeatureCollectorTests.cs` — self-contained tests (`RunAll()`)
3. `FIXES_FEATURES_LOG.md` — this log

---

## 1. English — What was built / ما تم بناؤه

A fully self-contained process telemetry collector that answers **"WHO is pressuring the system"** and merges
process-level extras with the existing **18 base telemetry features** into one **28-element enriched vector**
for the new GRU predictor (built by the parallel agent — this deliverable only produces the vector).

### Contract compliance (implemented verbatim)

```csharp
namespace ClearWin
{
    public static class ProcessFeatureCollector
    {
        public const int BaseFeatureCount = 1;            // 18 — matches MLFeatureVector order
        public static int EnrichedFeatureCount { get; }   // 28 = 18 + 10 extras
        public static double[] Collect(SystemState state);// length == 28, always finite, never throws
    }
}
```

| Contract guarantee | Implementation |
|---|---|
| Never throws | Whole body in try/catch; per-process reads individually guarded; enumeration failure keeps last good snapshot; absolute fallback = neutral vector |
| Always finite | `Sanitize()` replaces NaN/Inf with documented neutrals (50 for growth index 21, 0 elsewhere) |
| Cheap on tick thread | Process enumeration amortized to ≤1 per 3 s (same interval pattern as `SmartAgent._cachedProcesses`); per-call work = one `double[28]` + arithmetic over a pre-sorted immutable snapshot |
| Thread-safe | Single `_refreshLock` serializes refresh; immutable `ProcessSnapshot` published by volatile reference swap; all dictionaries mutated only under the lock |
| No P/Invoke, no new deps | `System.Diagnostics` + `System.Collections.Generic` + `System.Threading` only; C# 7.3 / net472 clean (verified with bundled Roslyn 4.8, `/langversion:7.3`, 0 errors 0 warnings) |

### Complete feature table (exact indices — the predictor agent codes against this)

| Idx | Feature | Source | Semantics | Range | Neutral on failure |
|-----|---------|--------|-----------|-------|--------------------|
| 0 | CpuUsage | `state.CpuUsage` | CPU % (percent scale, predictor normalizes) | 0–100 | 0 |
| 1 | RamUsage | `state.RamUsage` | RAM % | 0–100 | 0 |
| 2 | GpuUsage | `state.GpuUsage` | GPU % | 0–100 | 0 |
| 3 | DiskUsage | `state.DiskUsage` | Disk % | 0–100 | 0 |
| 4 | CpuTemp | `state.CpuTemp` | CPU temp °C | raw | 0 |
| 5 | GpuTemp | `state.GpuTemp` | GPU temp °C | raw | 0 |
| 6 | Fps | `state.Fps` | Current FPS | raw | 0 |
| 7 | Fps01Low | `state.Fps01Low` | 1% low FPS | raw | 0 |
| 8 | FpsStability | `state.FpsStability` | FPS stability | 0–100 | 0 |
| 9 | ProcessCount | `state.ProcessCount` | Live process count | raw | 0 |
| 10 | HourOfDay | `DateTime.Now` | `Hour + Minute/60` (same formula as `BuildFV`) | 0–24 | — (never non-finite) |
| 11 | MinuteOfHour | `DateTime.Now` | Minute | 0–59 | — |
| 12 | IsGaming | `state.IsGame` | 0/1 | {0,1} | 0 |
| 13 | IsOnBattery | `!state.IsCharging` | 0/1 — see deviation D1 | {0,1} | 0 |
| 14 | BatteryLevel | `state.BatteryLevel` | Battery % — see deviation D2 | 0–100 | 0 |
| 15 | CpuTrend | — | See deviation D3 (BuildFV(s) explicit-snapshot semantics) | diff scale | 0 |
| 16 | RamTrend | — | See D3 | diff scale | 0 |
| 17 | TempTrend | — | See D3 | diff scale | 0 |
| **18** | **top1RAMShare** | collector cache | Top **non-system** process working set ÷ used RAM × 100 | 0–100 % | 0 |
| **19** | **top3RAMShare** | collector cache | Top-3 non-system combined ÷ used RAM × 100 (always ≥ [18]) | 0–100 % | 0 |
| **20** | **ramConcentration** | collector cache | Herfindahl-style: Σ(shareᵢ²) over top-10 non-system × 100 (100 = one process owns all used RAM) | 0–100 | 0 |
| **21** | **topProcessGrowth** | collector cache | % change of top process working set over ≥50 s reference interval; mapped `50 + 0.5·growth%` so **50 = no change**, +100 % growth → 100 | 0–100 | **50** |
| **22** | **totalThreadCount** | collector cache | `min(100, Σthreads / 10)` over ALL processes (system counted) | 0–100 | 0 |
| **23** | **totalHandleCount** | collector cache | `min(100, Σhandles / 20)` over ALL processes | 0–100 | 0 |
| **24** | **processCountDelta** | collector cache | Genuinely new PIDs (first-seen tracking) in last 60 s, clamped; **neutral 0 until 60 s of collector history exist** (warmup guard, see E5) | 0–100 | 0 |
| **25** | **topProcessIsGame** | local game-table mirror | 0/1 — is the attributed top process a known game/emulator? | {0,1} | 0 |
| **26** | **topProcessIsSystem** | local system-table mirror | 0/1 — is the **raw** top process (INCLUDING system) in SYSTEM_PROCESSES? See E6 | {0,1} | 0 |
| **27** | **pageFaultsDelta** | — | **RESERVED, always 0** — P/Invoke deliberately skipped (section 4) | 0 | 0 |

`EnrichedFeatureCount = 28` (BaseFeatureCount 18 + ExtraFeatureCount 10: indices 18–26 active, 27 reserved).

### Base-18 mapping deviations (documented per contract "for any field SystemState lacks … and document")

- **D1 — IsOnBattery:** `SmartAgent.MLModel.cs BuildFV(s)` computes `(!s.IsCharging || _isOnBattery)`. The
  collector is self-contained and cannot read the agent-private `_isOnBattery`, so it uses `!s.IsCharging` only.
  Consequence: on battery-less desktops (IsCharging=false) the feature reads 1 — same convention the engine's
  own explicit-snapshot path uses; the predictor can disambiguate with [14] BatteryLevel.
- **D2 — BatteryLevel:** `BuildFV(s)` falls back to `_batteryPercent` when `s.BatteryLevel <= 0`; no such
  fallback exists here → `s.BatteryLevel` is mapped verbatim (0 when the state has no battery info).
- **D3 — CpuTrend/RamTrend/TempTrend:** `SystemState` carries no previous-state pair. The engine's
  explicit-snapshot path `BuildFV(SystemState s)` (SmartAgent.MLModel.cs:943) sets all three trends to **0**;
  this collector mirrors that verbatim (0 = "no change" neutral for a diff-scale feature). The generic
  0.5-neutral rule was applied to ratio-scale fields only; deviation documented here for the predictor's log.

### Extras design decisions

- **E1 — System-process exclusion:** `SYSTEM_PROCESSES` is mirrored verbatim from `SmartAgent.cs:80`. System
  processes (explorer/dwm/csrss/svchost/…) are **excluded from top-consumer attribution** (not attributable
  pressure) but **counted in totals** ([22]/[23]) and in the raw top used by [26]. A process whose name is
  unreadable (access-denied) is excluded from attribution (unknown ≠ attributable) but kept in totals.
- **E2 — Used-RAM denominator ([18]/[19]/[20]):** prefers `state.UsedRamGB × 1 GiB` (the engine's real
  measurement); when the state lacks it (0), falls back to **Σ working sets of all processes** as a documented
  proxy. If neither is positive, all three shares are the neutral 0.
- **E3 — Growth interval ([21]):** each PID keeps a working-set reference sample; once ≥50 s old the growth
  `%` is computed and the reference refreshes, so the value updates roughly every 50–53 s and maps to
  `50 + 0.5·growth%` clamped [0,100] (50 = no change; +100 % growth saturates at 100; −100 % shrink → 0).
  Values older than 150 s decay to neutral 50. A top process with no history yet reads 50.
- **E4 — Thread enumeration budget:** `Process.Threads.Count` is the only expensive read (materializes a
  thread collection). It is budget-capped at 300 ms per refresh; processes beyond the budget contribute 0
  threads but are still counted otherwise. Harmless in practice because [22] saturates at 1000 total threads
  (`min(100, t/10)`) — measured 2119 threads on the dev machine → [22]=100 (same for [23]: ~100 k handles).
  **Predictor note:** treat [22]/[23] as coarse saturated indicators on desktop-class machines.
- **E5 — processCountDelta ([24]):** implemented via per-PID **first-seen** tracking (gross new processes),
  which is more faithful to "new processes in last ~60 s" than a net count-delta. Two guards: (a) dictionaries
  are rebuilt each refresh so dead PIDs prune automatically (bounded memory); (b) **warmup**: until 60 s of
  collector history exist, every live PID would look "new", so the feature reports neutral 0 (verified: a
  cold probe reported 100 before the guard, and 2 genuine spawns after 62 s with it).
- **E6 — topProcessIsSystem ([26]):** the attributed top (which drives [18]–[21], [25]) excludes system
  processes by construction, so a system-exclusion-based flag would be constant 0. The flag therefore refers
  to the **raw top including system processes**: [26]=1 means "the single largest RAM consumer is an OS
  process" (pressure not attributable to any app) — a genuinely informative signal. Documented here so the
  predictor's semantics match.

### Isolation-vs-dedup tradeoff (required note)

The collector deliberately does **not** share `SmartAgent._cachedProcesses`. It runs its own ≤3 s-interval
`Process.GetProcesses()` enumeration and extracts immutable scalars (pid/name/WS/handles/threads/cpu-ms),
disposing every `Process` handle inside the refresh — no `Process` object ever escapes, which also avoids the
disposal-race window the engine's shared `Process[]` cache has (see SmartAgent.cs:1801-1834 comments).
**Tradeoff:** a second enumeration every ~3 s (measured ~200–450 ms per refresh on a 175-process machine,
amortized off the hot path by the cache; `Collect()` itself is sub-ms on cache hits). Accepted because
isolation > dedup for this subsystem: it can never deadlock, corrupt, or be corrupted by the god-object
caches. If integration later wants dedup, the cleanest path is exposing the engine's snapshot to this
collector behind the same 3 s contract — not reusing live `Process[]` objects.

### P/Invoke decision — index [27] pageFaultsDelta/ioDelta: **SKIPPED (always 0)**

Per the contract's escape clause, no `NtQueryInformationProcess` / `NtQuerySystemInformation` marshaling was
added. Rationale: (1) the correct information-class constants and 32/64-bit struct layouts could not be
**verified** in this environment without risk — wrong marshaling (e.g., reading page-fault counters from the
wrong offset/CLASS) yields silently corrupted features, and "wrong marshaling is worse than a missing
feature"; (2) the core 9 extras need **no** P/Invoke — `WorkingSet64/HandleCount/Threads/TotalProcessorTime`
cover every active feature; (3) index 27 is reserved at 0 so the vector length (28) and all indices are
stable — a future milestone can fill [27] without breaking the predictor contract.

### Empirical verification evidence (real runs, Zero-Mock)

- **Compile:** bundled Roslyn 4.8 (`tools\roslyn-4.8.0\tasks\net472\csc.exe`), `/langversion:7.3`, against
  `AgentModels.cs` (SystemState) — **0 errors, 0 warnings** (after removing one unused-variable warning).
- **Test suite:** throwaway console host (in `C:\Users\Public\pfhost`, **deleted after verification** — nothing
  was left in the repo or %LOCALAPPDATA%) ran `ProcessFeatureCollectorTests.RunAll()`:
  **8/8 passed in 5.5 s** (budget < 45 s; the 4 s sleep test dominates).
- **Vector dump (synthetic state):** base-18 exact (CPU 37.5, RAM 62, GPU 11, disk 88, temps 55/44, FPS
  144/90/76, PCount 210, IsGaming 1, IsOnBattery 1, Battery 65, trends 0, time-of-day live); extras:
  [18]=6.90 % top1 (MsMpEng, 530 MB — correctly attributed, explorer correctly excluded), [19]≥[18],
  [20]=0.52, [21]=50 neutral, [22]=[23]=100 (saturated as designed), [24]=0 (warmup), [25]=[26]=0, [27]=0.
- **Growth probe (62 s real-time):** [21] moved 50.00 → 48.90 (genuine −2.2 % working-set change of the top
  process computed after the ≥50 s reference interval); [24] = 2 genuine new processes after the 60 s
  baseline — both mechanisms proven on the real process table.
- **Bug found & fixed during verification:** `Process.HasExited` throws `Win32Exception` (access denied) for
  98 of 175 system/protected processes on this machine, which originally dropped them from all totals; every
  per-process read is now individually guarded, so protected processes count toward totals while remaining
  excluded from attribution by the system mirror.

### Tests (src\ProcessFeatureCollectorTests.cs — entry point `RunAll()`)

| # | Test | Verifies |
|---|------|----------|
| 1 | CollectShape | Length == EnrichedFeatureCount, all finite — synthetic all-fields state + defaults pass |
| 2 | CountContract | BaseFeatureCount==18; EnrichedFeatureCount==18+10 documented extras (==28) |
| 3 | BaseSliceMatchesState | Base-18 spot-checks: CPU/RAM/GPU/disk/temps/FPS/0.1%/stability/PCount/hour/minute/IsGaming/IsOnBattery(both charging states)/BatteryLevel/trends neutral |
| 4 | RealProcessTableAttribution | Two collects 4 s apart (real table): [18],[19],[20] ∈ [0,100], [19]≥[18], ≥1 process attributed, [18]>0 |
| 5 | ThreadHandleTotalsSane | [22]>0 and [23]>0, both ≤100 |
| 6 | CacheReuseWithin3s | Internal enumeration counter (test hook) does not move across repeated Collect calls within 3 s |
| 7 | FlagsBinaryAndSystemExclusion | [25],[26] ∈ {0,1}; attributed top is never explorer/dwm or any mirrored system name |
| 8 | NullAndDefaultStateNoThrow | `Collect(null)` and `Collect(new SystemState())` never throw, full finite vector |

Test hooks are `internal` (same-assembly only): `DebugEnumerationCount`, `DebugTopAttributedProcessName`,
`DebugAttributedProcessCount`, `ResetCacheForTests` — all tagged `PROCFEATURES-V1`.

---

## 2. العربية — الملخص التفصيلي

**المهمة:** بناء مجموعة تجميع ميزات على مستوى العمليات (UPGRADE ITEM #2) تجيب على سؤال "مَن الذي يضغط على
النظام؟" — أكبر مستهلكي الرام، تركّز الاستهلاك، نمو الذاكرة لكل عملية، ومجموعات الخيوط والمقابض — وتدمجها
مع ميزات القياس الأساسية الـ18 الحالية في متجه واحد من 28 عنصرًا لمُتنبئ الـGRU الجديد (يبنيه وكيل موازٍ —
هذا التسليم ينتج المتجه فقط).

**ما تم تسليمه (3 ملفات جديدة فقط، لم يُلمَس أي ملف قائم):**
- `src\ProcessFeatureCollector.cs`: جامع ذاتي الاحتواء تمامًا، بكاش خفيف خاص به يتجدد كل ≤3 ثوانٍ
  (نفس نمط `SmartAgent._cachedProcesses`)، يستخرج قيمًا رقمية ثابتة (pid/الاسم/حجم مجموعة العمل/المقابض/
  الخيوط/معالج) ويتخلص من كل مقابض العمليات داخل دورة التحديث — لا كائن `Process` يتسرب خارج الجامع،
  متفاديًا بذلك سباقات التخلص الموجودة في كاش المحرك المشترك.
- `src\ProcessFeatureCollectorTests.cs`: 8 اختبارات ذاتية مع نقطة الدخول `RunAll()` — ترمي استثناء عند أول
  فشل، وتطبع `V ProcessFeatures: <الاسم> <ms>` لكل اختبار وملخصًا في النهاية. زمن التشغيل المقاس 5.5 ثوانٍ
  (الميزانية < 45 ثانية).
- `FIXES_FEATURES_LOG.md`: هذا السجل (جدول الميزات الكامل بالفهارس والدلالات والمدى + قرارات التصميم).

**النتائج العملية الموثقة (Zero Mock — تشغيل حقيقي):**
- الترجمة بنجاح بصفر أخطاء وصفر تحذيرات عبر Roslyn 4.8 المدمج بوضع `/langversion:7.3` على net472.
- 8/8 اختبارات ناجحة على جدول العمليات الحقيقي؛ أعلى عملية منسوبة هي MsMpEng (530 م.ب) بينما explorer
  مستبعد كعملية نظام كما هو مطلوب.
- فحص نمو الـ62 ثانية أثبت أن [21] ينتقل من 50 (محايد) إلى 48.90 عند تغيّر حقيقي −2.2% في حجم مجموعة عمل
  العملية الأعلى، وأن [24] يسجّل عمليتين جديدتين حقًا بعد اكتمال خط الأساس 60 ثانية.
- عيب اكتُشف وأُصلح أثناء التحقق: `Process.HasExited` يرمي `Win32Exception` (رفض وصول) لـ98 عملية نظام/محمية
  من أصل 175 — الآن كل قراءة لكل عملية محروسة على حدة فتُحتسب العمليات المحمية في المجاميع مع بقائها مستبعدة
  من الإسناد عبر مرآة عمليات النظام.

**الحياد مقابل التكرار (مطلوب توثيقه):** الجامع لا يشارك كاش SmartAgent عمدًا (العزل أهم من إلغاء التكرار):
تكلفة enumeration ثانية كل ~3 ثوانٍ (200–450 ms مقاسة، موزعة خارج المسار الساخن) مقابل ضمانة ألّا يتسبب هذا
الجزء في deadlock أوفساد أو يتأثر بهما أبدًا.

**قرار الـP/Invoke:** الميزة الاختيارية [27] pageFaultsDelta **تُركت صفرًا** — لا يمكن التحقق من ثوابت
فئات `NtQueryInformationProcess` وتخطيطات الهياكل هنا دون مخاطرة، و"التخطيط الخاطئ أسوأ من ميزة ناقصة"،
والميزات التسع النشطة لا تحتاج أي P/Invoke. الفهرس 27 محجوز بصفر ليبقى طول المتجه (28) وكل الفهارس ثابتة
عند أي تعبئة مستقبلية.

**ملاحظات للوكيل الرئيسي (lead):**
1. ملفا `src\*.cs` الجديدان يُلتقطان تلقائيًا بمشروعات SDK-style (لا تعديل مطلوب في `ClearWin.csproj` أو
   `ClearWin.Tests.csproj` — قائمة الحذف في اختبارات المشروع لا تشملهما).
2. تشغيل الاختبارات يحتاج سطرًا واحدًا عندك: استدعاء `ProcessFeatureCollectorTests.RunAll();` داخل
   `TestEntry.cs`/`TestRunner` — لم أعدّل أي ملف قائم التزامًا بالنطاق الحصري.
3. عقد متنبئ GRU: الطول 28؛ [0..17] الأساس بنفس ترتيب `MLFeatureVector.ToArray()`؛ [18..26] الإضافات
   النشطة؛ [27] محجوز صفر. [22]/[23] تتشبّعان عند 100 على أجهزة سطح المكتب (صُممتا كذلك) — تعامل معهما
   كمؤشرات خشنة. [24] محايد صفر خلال أول 60 ثانية من عمر الجامع. [26] يشير لأعلى عملية خام **شاملة**
   العمليات النظامية (انظر E6 أعلاه).
4. `MEMORY.md` لم يُحدَّث — خارج نطاق الكتابة الحصري؛ يُرجى توثيق هذا البند فيه عند الدمج.
5. جداول تصنيف الألعاب/الأنظمة **مُقلَّدة نسخًا** داخل الجامع (وليست مرجعًا) لبقائه مستقلًا — عند تغيير
   `KNOWN_GAMES`/`GAME_INDICATORS`/`SYSTEM_PROCESSES` في SmartAgent يجب مزامنة النسخ المحلي (مُعلَّق بوسم
   `PROCFEATURES-V1` في الكود).

---

*Tag: PROCFEATURES-V1 — created 2026-12-10 by dev-features. No existing file modified; no builds run against
the project; no git operations; %LOCALAPPDATA% untouched; verification artifacts created outside the repo
were deleted afterwards.*