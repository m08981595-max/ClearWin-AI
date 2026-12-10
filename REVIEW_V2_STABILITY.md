# REVIEW_V2_STABILITY — مراجعة استقرار ثانية (V2) ClearWin 2.7.7

**التاريخ:** 2026-12-10
**المُراجِع:** وكيل مراجعة استقرار (senior reliability review) — القراءة فقط (READ-ONLY) على كل الكود المصدري؛ هذا الملف هو المخرج الوحيد المكتوب.
**المنهجية:** قراءة `FIXES_STABILITY_LOG.md` ثم تحقق مباشر (grep + read) من أعلى الإصلاحات في الكود الحالي بأدلة `file:line`، ورسم خرائط استحواذ الأقفال (lock-acquisition maps) على المسارات الرئيسية لإثبات عدم وجود cycle، وفحص Pairing كامل لـ `TimerResolutionManager`، ثم استخراج أعلى المخاطر المتبقية من `AUDIT_STABILITY_V1.md` (F9–F24) + مخاطر جديدة ظهرت من المراجعة نفسها.
**قيود:** لا builds، لا git، لا تشغيل للتطبيق. C# 7.3 / .NET 4.7.2 / WPF.

---

## 1) جدول الأحكام — F1..F8 (verdict table)

| # | الحكم | الدليل (file:line) | ملاحظات / بقايا |
|---|---|---|---|
| **F1+** F20 — مدير timer-resolution مركزي | ✅ **FIXED (مع بقايا)** | `src\TimerResolutionManager.cs:34-136` (فئة جديدة، ref-count حقيقي باسم مالك، `ApplyBestLocked` ذري تحت قفل واحد). مواقع التحويل مؤكد: `MainWindow.cs:755` (Boot Acquire)، `MainWindow.cs:607` (Boot Release في Closed)، `MainWindow.Logic.cs:1847, 2224` (GameMode Acquire)، `:2432` (GameMode Release)، `:2717-2726` (Toggle عبر `IsOwnerActive`)، `SmartAgent.cs:4904, 5002, 5177, 5272, 6723/6727/6731`، `SmartAgent.ContinuousOptimization.cs:202`. الحقل القديم `_timerResActive` صار property تفويض: `MainWindow.cs:311`. الحقول الورثية `SmartAgent.cs:316-319` (`#pragma warning disable 0414,0169`). | **بقايا:** (أ) ملاك "sticky" بلا Release التشغيلي أبداً — راجع §3 والخطر #2؛ (ب) `SmartAgent.ToolTraining.cs:824-831, 864` ما زال يستدعي `NtSetTimerResolution` مباشرة ويعاير `_timerResRefCount` الوراثي — تجاوز معروف ومؤجل (بند §9.1 في سجل الإصلاحات). |
| **F2** — I/O حاجب على خيط UI (ضمن النطاق) | ✅ **FIXED (نطاقياً)** | `MainWindow.Logic.cs:175` (scheduler RAM>85% → `Task.Run`)، `:177` (autoRamClean → `Task.Run`)؛ `MainWindow.Pages.cs:1361-1380` (Ping → `Task.Run` + `Dispatcher.BeginInvoke`)، `:214`، `:1030` (مؤشّرات STABILITY-FIX F2 موجودة)؛ `MainWindow.cs:945`، `:1855` (ترمز الإغلاق/التسريع). | **بقايا خارج النطاق (معترف بها):** `ExecutePrivilegedAction` (حتى 130s) و`CreateClearWinRestorePoint` و`ExecuteCleanupSafe` في `MainWindow.WebUi.cs`/`AdminSessionManager.cs` ما زالت على خيط UI — ملك وكيل الأمان/الدمج. |
| **F3** — `_stateLock` محبوس أثناء WMI/Process I/O | ✅ **FIXED** | حقول الكاش الجديدة `SmartAgent.cs:665-675` (`_bootQueryRunning`, `_fgPathCachePid/Path/Time`, TTL=2s). استعلام boot WMI انتقل إلى `Task.Run` بنمط `CompareExchange` نفسه: `SmartAgent.cs:2224-2259`. كاش مسار العملية الأمامية بدل `MainModule.FileName` كل 500ms تحت القفل: `SmartAgent.cs:2009-2028`. | **بقايا:** عند cache miss ما زال `MainModule.FileName` يعمل تحت `_stateLock` (تخفيف وليس إزالة)؛ قراءات vendor GPU SDK تحت `_stateLock` لم تُنقل (لم يرد ادعاء بإصلاحها). |
| **F4** — `_decisionLock` محبوس أثناء تنفيذ OS (~16s) | ✅ **FIXED** | القفلان معاً وتوثيق قاعدة الترتيب: `SmartAgent.cs:209-219` ("outer = `_executionLock`, inner = `_decisionLock` — Never acquire `_executionLock` while holding `_decisionLock`"). Tick: `:1741-1750` (`lock (_executionLock) { AnalyzeAndDecide(); }`). ExecuteDecision: `:4070-4092` (`lock (_executionLock) { ExecuteDecisionCore(d); }` — Monitor reentrant). `_decisionLock` بقي لمقاطع جدول قصيرة: `:4512-4567` (Stats updates)، `:3713-3728` (EnqueueOutcomeBatch)، `:6811/6827` (decision log)، وقرارات UI leaf: `:1005-1022` (Stats)، `:376-377` (DecisionHistory/Log)، `SmartAgent.Accessors.cs:30-294`. | الإثبات الكامل لانعدام الـ cycle في §4. |
| **F5** — هشاشة الـ tick ذات الـ try الواحد | ✅ **FIXED** | `RunSafe` الجديدة: `SmartAgent.cs:1461-1465` (try/catch + `LogError("Tick."+name)`). كل المجموعات ملفوفة: `:1506` (SelfTest)، `:1517` (IdleDetection)، `:1566` (PriorKnowledge)، `:1573` (FramePacing)، `:1583` (NetworkTuning)، `:1592` (HealthScore)، `:1612` (SelfHealth)، `:1623` (ThermalAndLimits)، `:1635` (Intelligence ×8)، `:1647` (Advanced ×11)، `:1667` (Elite ×10)، `:1681` (RL2Maintenance)، `:1691` (Research ×7)، `:1707` (Enterprise ×3)، `:1719` (Graph)، `:1729` (ToolTraining)، `:1732` (AdvancedIntelligence ×4)، `:1740` (SavePreOptState)، `:1744` (Decide). الذيل المحصّن دائماً — كل جزء try/catch مستقل: `:1755-1756` (ProcessDeferredWork)، `:1757-1765` (speedometer)، `:1766-1767` (CheckAutoRollbackTimer)، `:1768-1780` (status log). | مطابق لادعاء السجل سطراً بسطر. |
| **F6** — سباق ترتيب الإغلاق في `Closed` | ✅ **FIXED** | `ArmKillSwitch` جديدة (ترفع `_killSwitchActive` بلا rollback كامل): `SmartAgent.cs:1467-1474`؛ الحقل `volatile`: `:1315`؛ وأول بند في `Tick` خروج فوري: `:1478`. المعالج الأول في `MainWindow.cs:534-585`: إيقاف الـ timers (`:538-540`) → `ArmKillSwitch()` (`:551`) → انتظار محدود 3 ثوانٍ بنقرات 100ms على `Volatile.Read(ref _agentTickBusy)` (`:552-562`) → مسارات الـ revert (`:564-571`). `_agentTickBusy` يُضبط/يُمسح فعلاً: `MainWindow.Logic.cs:764, 777` (CompareExchange/Exchange). المعالج الثاني: `MainWindow.cs:600-621` (Release("MainWindow.Boot") → RevertGameMode → EmergencyStopAllOptimizations → RestoreBalancedOrPreviousPowerPlan → `_agent.Stop()`؛ و`Stop()` نفسها ترفع kill-switch أولاً ثم `ResetTimerResolution→ReleaseAll`: `SmartAgent.cs:7674-7684`). | **بقايا مقبولة:** حد الـ 3 ثوانٍ قد ينتهي أثناء `powercfg WaitForExit` (~16s) فيبقى سباق نظري محدود جداً؛ و`Environment.Exit(0)` في نهاية الإغلاق يبتلع أي cleanup متأخر. ملاحظة مُطمئنة: طلبات `NtSetTimerResolution` مرتبطة بعمر العملية، فالنظام يستعيدها تلقائياً عند موت العملية حتى لو تأخر `ReleaseAll`. |
| **F7** — جداول RL2 بلا سقف كامل | ✅ **FIXED** | الحارس الموحّد `EnsureStateCapacityLocked`: `SmartAgent.RL2.cs:208-229` (eviction حتى تنزل الجداول الأربعة تحت `RL2_MAX_STATES=400` + حارس حل `guard++ < 10000` + كسر إذا لم يُEvict شيء). `EvictColdestState` تفحص اتحاد الجداول الأربعة: `:234-257`. طُبِّق في كل المنشئات: `SetStateQValue :200-206`، `SetStateQBValue :275-281`، visits في `RecordRLExperience :354-364`، target في `UpdateStateQTargets :465-469`، `SeedStateQValue :515-517`. إصلاح snapshot regression: `:450-459` (نسخ صفوف `_stateQ` قبل foreach حتى لا يرمي eviction استثناء "Collection was modified"). ترتيب التحميل: `LoadRL2Data :694-711` (صف visits بزيارة ≥1 يُنشأ قبل Q/QB/Target + `break` عند 400). | — |
| **F8** — `OverlayWindow.CleanAllWorkingSets` بلا حراس | ✅ **FIXED (أخطر مسار)** | `OverlayWindow.cs:658-699`: حارس لعبة `IsLikelyGameForeground()` مع رسالة تأجيل (`:667-671`)؛ blacklist: `SmartAgent.SYSTEM_PROCESSES` + عملية ClearWin نفسها (`selfPid`) + PID≤4 + العملية الأمامية (`fgPid`) (`:672-684`)؛ dispose لكل عمليات المصفوفة في finally (`:691-694`)؛ تسجيل عدد المقصوص للـ audit (`:695`). | **بقايا معترف بها:** التكرارات الأخرى (`OverlayControls.cs:84-100`، `SmartAgent.ToolTraining.cs:719-766`، `AdminHelperProgram.cs:469-503`) ما زالت بلا توحيد — التوحيد المعماري الكامل مؤجل لقرار lead (بند §9.5). |

**الحكم الإجمالي على F1–F8:** 8/8 الإصلاحات المعلنة **منفذة فعلياً في الكود الحالي** بأدلة سطرية مطابقة للسجل، مع بقايا موثقة (ToolTraining bypass، sticky timer owners، مسارات F2/F8 خارج النطاق).

---

## 2) صحة TimerResolutionManager (بند 3 من المهمة)

### 2.1 جدول Acquire ↔ Release لكل مالك

| المالك (owner string) | Acquire | Release | التقييم |
|---|---|---|---|
| `MainWindow.Boot` | `MainWindow.cs:755` | `MainWindow.cs:607` (Closed فقط) | مثبّت (sticky) طوال عمر التطبيق — مقصود لإقلاع مستقر، لكنه يحمل 0.5ms حتى على Desktop/Battery |
| `MainWindow.GameMode` | `MainWindow.Logic.cs:1847, 2224` | `MainWindow.Logic.cs:2432` (RevertGameMode — يُستدعى عند خروج اللعبة و`Closed:613`) | ✅配对 صحيح |
| `MainWindow.Toggle` | `MainWindow.Logic.cs:2719` (مشروط بـ `IsOwnerActive :2717`) | `:2726` | ✅配对 صحيح، تبديل ذهاب/إياب آمن |
| `SmartAgent.Adaptive` | `SmartAgent.cs:6723/6727` (Gaming/Desktop) | `:6731` (غيرها) + `ReleaseAll` عند الاستثناء `:6737` | ✅配对 صحيح |
| `SmartAgent.BoostGamePriority` | `SmartAgent.cs:4904` | **لا يوجد Release تشغيلي** | ⚠️ sticky حتى `ReleaseAll` |
| `SmartAgent.DesktopSmoothness` | `SmartAgent.cs:5002` | **لا يوجد** | ⚠️ sticky |
| `SmartAgent.BalanceGameLoad` | `SmartAgent.cs:5177` | **لا يوجد** | ⚠️ sticky |
| `SmartAgent.FpsLock` | `SmartAgent.cs:5272` | **لا يوجد** | ⚠️ sticky |
| `SmartAgent.MicroOpt` | `SmartAgent.ContinuousOptimization.cs:202` | **لا يوجد** | ⚠️ sticky |

### 2.2 مسارات الإغلاق / kill-switch

- `EmergencyStopAllOptimizations` → `ReleaseAll()`: `SmartAgent.cs:1364-1374` ✅
- `Stop()` → ترفع `_killSwitchActive` أولاً ثم `ResetTimerResolution()` → `ReleaseAll()`: `SmartAgent.cs:7674-7684` + `:6742-6750` ✅
- `ArmKillSwitch` وحدها (`SmartAgent.cs:1471-1474`) لا تستدعي `ReleaseAll` — **تصميم صحيح**: الانتظار المرتب في `Closed` followed بـ `EmergencyStopAllOptimizations:614` ثم `Stop():621` يضمنان التحرير في نهاية المطاف.
- **Double-release آمن بنيوياً:** `Release` على مالك غير موجود ترجع `true` بلا أثر (`TimerResolutionManager.cs:88-91`)، و`ReleaseAll` تمسح الـ Dictionary ثم تعيد الضبط الافتراضي (`:99-106`) — نداءات متكررة idempotent.
- **مسارات الاستثناء:** كل نداءات Acquire/Release في مواقع الاستدعاء لفّـها try/catch؛ و`ApplyBestLocked` نفسها محصنة (`:112-134`).

### 2.3 ملاحظتان دقيقان

1. **دلالة فشل Acquire:** عند رفض `NtSetTimerResolution` (hr≠0) تُسجَّل الملكية في الـ Dictionary رغم فشل التطبيق (`:74-75` يسبق `ApplyBestLocked`) ثم ترجع `false`. الـ state self-heals عند أول Acquire/Release تالي (إعادة احتساب best)، لكن `IsOwnerActive` ستقول "نشط" بينما النظام لم يُضبط فعلياً. ليس خطر توقف — ملاحظة اتساق فقط.
2. **التجاوز المتبقي (bypass):** `SmartAgent.ToolTraining.cs:824-831` ما زال يستدعي `NtSetTimerResolution` مباشرة تحت `_timerResLock` الوراثي، والسطر `:864` يضغط النظام إلى 156250 **مباشرة** بينما قد تكون ملاك المدير لا تزال نشطة → تباعد لحظي بين حالة المدير وحالة النظام (يزول عند أول عملية مدير تالية). مؤجل صراحةً (بند §9.1) لكنه يبقى ثغرة اتساق حتى يُدمج.

---

## 3) إثبات ترتيب الأقفال — Lock-Ordering Proof (بند 2 من المهمة)

### 3.1 خرائط الاستحواذ لكل مسار رئيسي

**المسار A — Agent Tick** (خيط threadpool عبر `MainWindow.Logic.cs:764-777`، CAS على `_agentTickBusy`):

```
Tick()                                    SmartAgent.cs:1476
 └─ lock(_stateLock){ CollectSystemState }        :1507-1511   (داخلياً: _wmiLock قصير :2216، _listLock عبر AddSuggestion)
 └─ RunSafe("Decide"){ lock(_executionLock){ AnalyzeAndDecide() } }  :1744-1750
     └─ ProcessDecisions(decisions)               :2584  (لا يحمل _decisionLock هنا)
         └─ ExecuteDecision(d)                    :3646/:3669
             └─ lock(_executionLock)  [reentrant] :4086
                 └─ ExecuteDecisionCore
                     ├─ lock(_decisionLock){ Stats++ ... }  مقاطع قصيرة :4512-4567
                     └─ (محتمل) FinalizeOutcomeRecord :4583
                         └─ RecordRLExperience → lock(_rl2Lock)   RL2.cs:341
                             └─ IsGamingActive()                  MLModel.cs:1067-1077
                                 └─ IsGameRunning → CurrentState  SmartAgent.cs:7771-7774 → :940-955
                                     └─ lock(_stateLock) [snapshot 200ms]
 └─ الذيل المحصّن (deferred work / rollback timer)  :1751-1780  (بلا أقفال ثقيلة)
```

**الترتيب الظاهر:** `_executionLock` → `_decisionLock` → `_rl2Lock` → `_stateLock` → أوراق (`_listLock`, `_wmiLock`, `_journalLock`).

**المسار B — قراءات UI:** `Stats` → `lock(_decisionLock)` نسخ فقط (`SmartAgent.cs:1005-1022`)؛ `DecisionHistory/Log` → `:376-377`؛ `CurrentState` → `lock(_stateLock)` snapshot (`:940-955`)؛ `SmartAgent.Accessors.cs:30-294` كلها نسخ تحت `_decisionLock`. **لا تستحوذ أيّ منها على `_executionLock` أو `_rl2Lock` أو أي قفل آخر داخل نطاق الحبس — أوراق (leaves) صرفة.** هذا هو مكسب F4: لم يعد قراءة UI محجوبة بسلسلة powercfg.

**المسار C — ApprovePendingDecision (UI):** يحرّر `_approvalLock` **قبل** نداء ExecuteDecision (`SmartAgent.cs:1298-1304`) ثم يستحوذ على `_executionLock` وحده. ✅ لا عكس ترتيب.

**المسار D — FpsStabilizer:** `SmartAgent.FpsStabilizer.cs:249` يستدعي `ExecuteDecision` وهو **لا يحمل أي** من الأقفال الأربعة. ✅

**المسار E — RecordRLExperience من مسارات أخرى:** `TickOutcomeEvaluation` (عبر `RunSafe("PriorKnowledge")` — بلا أقفل، `SmartAgent.cs:1566-1571` → `RewardEngine.cs:275,301,352`)، و`EvaluateExecution` (threadpool، `SmartAgent.cs:6449-6453`)، و`RealLogImporter.cs:130`. كلها تستحوذ على `_rl2Lock` دون حمل `_decisionLock`/`_executionLock`/`_stateLock` من الخارج.

**المسار F — الإغلاق:** `EmergencyStopAllOptimizations`/`Stop` لا تحمل `_executionLock`/`_decisionLock`؛ تأخذ `_journalLock` قصيراً (`SmartAgent.cs:1431-1440`) و`_saveLock` (`:7704`) وقفل المدير `Sync` — كلها أوراق.

### 3.2 فحص الاتجاهات المحرّمة

1. **`_decisionLock` → `_executionLock` (ممنوع):** الاستحواذ على `_executionLock` يقع في موضعين فقط في كامل `src` (grep شامل): `SmartAgent.cs:1746` (أعلى Tick — لا قفل آخر محمول) و`:4086` (ExecuteDecision — المستدعون الثلاثة C/D/A تحقّق أنها لا تحمل `_decisionLock`). **النتيجة: لا مسار يعكس الترتيب.** ✅
2. **`_stateLock` → `_rl2Lock` (لعكس الحافة الموجودة):** الحافة `_rl2Lock` → `_stateLock` قائمة فعلاً (المسار A: `RecordRLExperience:341` → `IsGamingActive` → `CurrentState:945`). الفحص العكسي: `CollectSystemState` (تحت `_stateLock`) لا يستدعي أي دالة من `SmartAgent.RL2.cs`؛ و`GetCurrentRLState` (`ReinforcementLearning.cs:97-110`) و`GetCurrentRLStateKey` (`RewardEngine.cs:512-516`) **بلا أقفل** (قراءات حقول مباشرة)؛ و`SeedStateQValue`/`RunRL2Maintenance` لا تُستدعى من داخل `_stateLock`. **لا حافة عكسية.** ✅
3. **`_rl2Lock`/`_stateLock` → `_decisionLock`:** ملف `SmartAgent.RL2.cs` لا يحتوي أي `lock (_decisionLock)` (grep)؛ وبلوكات `_decisionLock` في `SmartAgent.cs`/`Accessors.cs` Copies حقولاً فقط ولا تنادي RL2. الحافة الوحيدة الممكنة `_decisionLock` → `_rl2Lock` (عبر `FinalizeOutcomeRecord:4583` إن كانت داخل نطاق قفل) هي **أحادية الاتجاه** — RL2 لا يستحوذ أبداً على `_decisionLock` فلا دورة. ✅
4. **بقية الأقفال أوراق:** `_listLock` (AddLog/AddSuggestion/ snaps)， `_wmiLock` (نسخ قصير `:2216-2220`)، `_journalLock`، `_approvalLock`، `_saveLock`، `_processCacheLock/_processCacheRefreshLock` (الترتيب الموثق refresh→cache في `:1804-1809`)، `_mlLock`، `_gameModeServicesLock` (`Logic.cs:2405, 2438`) — لا تُحتمل داخلها أي من الأقفال الأربعة في المسارات المفحوصة.

### 3.3 الحكم

**الغراف الجزئي المتسق:** `_executionLock` ≻ `_decisionLock` ≻ `_rl2Lock` ≻ `_stateLock` ≻ {`_listLock`, `_wmiLock`, `_journalLock`, `_approvalLock`, `_saveLock`, ...}. **لا cycle على أي مسار رئيسي (Tick / ExecuteDecision / RecordRLExperience / UI reads / shutdown).** القاعدة موثقة في الكود نفسه عند `SmartAgent.cs:217-218` ويجب أن تُنص في `MEMORY.md`/توثيق معماري عند الدمج (التدقيق V1 لاحظ أن الترتيب كان غير موثق سابقاً).

**تحفظ منهجي:** إثبات static على المسارات الرئيسية + grep شامل لمواضع الاستحواذ على القفلين الحرجين؛ الكود partial-classes عبر عشرات الملفات، وأي إضافة مستقبلية تحمل `_decisionLock` وتنادي `ExecuteDecision` ستكسر العقد — يُوصى بـ `Debug.Assert`/فحص في `ExecuteDecision` يرفض الاستحواذ تحت `_decisionLock` (أو توثيق obligatoire في AGENTS.md).

---

## 4) أعلى 5 مخاطر الاستقرار المتبقية (Top-5) مع إصلاحات دنيا ملموسة

### الخطر #1 — F9 (P1، غير مُصلَح): فجوة جلسة AdminHelper — عملية مرتفعة يتيمة + فشل صامت دائم
**الوضع:** عند timeout يُهدَم `_pipeClient` بينما `ReadLineAsync` معلق، و`_helperProcess` المرتفع لا يُقتل (يتيم حتى خروج التطبيق — watchdog `AdminHelperProgram.cs:100-139` يعتمد `parent.WaitForExit()`)، ولا إعادة اتصال: كل الإجراءات المتمتزة (flush DNS، restore point، tweak apply/undo — `MainWindow.Pages.cs:1678, 1779, 1919`) تفشل بـ NOT_CONNECTED حتى رفع صلاحيات جديد يدوي (`AdminSessionManager.cs:300-403`، والسطر 224-233 catch عام بلا تنظيف — F24).
**الأثر:** تسريب عملية مرتفعة + تعطيل وظيفي كامل لمسار الصلاحيات بعد أول timeout + نافذة ObjectDisposedException غير مرصودة.
**الإصلاح الأدنى:** في مسار timeout: استهلاك/إلغاء `readTask`، ثم `proc.Kill()` صريح، ثم إما إعادة تشغيل الـ helper بنفس الـ pipe (re-elevate مع backoff محدود) أو إخطار UI صريح بزر "إعادة تفعيل"؛ وتوحيد التنظيف في `finally`local في `RequestAdminElevationAsync` (F24) بنفس نمط `TerminateAdminSession:237-280`.

### الخطر #2 — جديد من هذه المراجعة: ملاك timer "sticky" بلا تحرير تشغيلي + تجاوز ToolTraining
**الوضع:** خمسة ملاك (`SmartAgent.BoostGamePriority:4904`, `DesktopSmoothness:5002`, `BalanceGameLoad:5177`, `FpsLock:5272`, `MicroOpt` في `ContinuousOptimization.cs:202`) + `MainWindow.Boot:755` تستحوذ على 0.5ms/1ms ولا يوجد أي `Release` تشغيلي لها — التحرير الوحيد عبر `ReleaseAll` عند الإغلاق/طوارئ. أي أن الجلسة المكتبية/البطارية الكاملة قد تُبقى الطلب عالقا حتى خروج التطبيق (وهو يعمل days حسب MEMORY.md). يفوقها تجاوز `SmartAgent.ToolTraining.cs:824-831, 864` المباشر الذي يباعد حالة المدير عن حالة النظام.
**الأثر:** استنزاف بطارية + تذبذب غير مقصود في سياسة الـ timer — جزء من عرض F1 الأصلي ("left applied forever") لم يُغلق تشغيلياً، بل جُسِّر فقط عند الإغلاق.
**الإصلاح الأدنى:** (أ) في `UpdateAppMode` عند الخروج من Gaming/إيقاف الوضع → `TimerResolutionManager.Release("SmartAgent.BoostGamePriority"/"FpsLock"/"BalanceGameLoad")`، وتحرير `MicroOpt` عند إيقاف continuous optimization؛ (ب) نقل كتلة ToolTraining إلى `Acquire("ToolTraining", resolution)` وحذف الاعتماد على `_timerResRefCount` (مطابقة لاقتراح السجل §9.1)؛ (ج) اعتبار `MainWindow.Boot` طلباً مؤقتاً (تحريره بعد نافذة الإقلاع أو تخفيضه إلى 10000 على Desktop).

### الخطر #3 — F13 + F14 (P2): مخزن دائم غير atomically + كتابة ملف متزامنة في مسار القرار
**الوضع:** `AiPersistentMemory.Save` يمسح الملف الأصلي ثم ينقل `.tmp` (`AiPersistentMemory.cs:232-238`) — نافذة crash تفقد حتى 3000 سجل بلا `.bak`؛ و`OnDecision` (يُطلق الآن من `ProcessDecisions:3653` — تحسّن جزئي بفعل F4 إذ لم يعد تحت `_decisionLock` بل تحت `_executionLock` على خيط الـ tick) ما زال يقود `RecordPersistentDecision` → كتابة ملف محتملة متزامنة (`MainWindow.Memory.cs:140-154`) تطيل مدة تنفيذ الـ tick على أقراص بطيئة.
**الأثر:** فقدان ذاكرة learnt عند crash توقيتياً + jitter في إيقاع الـ tick.
**الإصلاح الأدنى:** `File.Replace(tmp, path, backupPath: true)` (يحفظ `.bak` تلقائياً)، ونقل إطلاق أحداث الـ decision إلى قائمة تُصرَف خارج نطاقات الأقفال (نمط `AddLogOpt` الموجود).

### الخطر #4 — F17 (P2): سباق حالة tweak-evaluation أحادية الخانة يلوّث إشارة RL
**الوضع:** `_tweakEvalArmed/_tweakEvalScript` والـ baselines تُكتب من خيط UI (`BeginTweakEvaluation` — `SmartAgent.cs:6232-6257`) وتُقرأ/تُصفَّر من threadpool بعد `Task.Delay` (`EvaluateExecution:6410-6464`) بلا قفل ولا CompareExchange؛ tweakان متتابعان بسرعة يقيّلان reward خاطئة إلى `RecordRLExperience:6453`.
**الأثر:** تلوث Q-table (إشارة تعلم خاطئة مزمنة) — أخطر نوع أخطاء لأنه صامت ومتراكم.
**الإصلاح الأدنى:** `Interlocked.CompareExchange(ref _tweakEvalBusy, 1, 0)` في Begin مع رفض الثاني (نفس نمط `_isTrainingInProgress` في `MLModel.cs:1062`)، وقراءة الحالة في Evaluate داخل نفس النطاق الذري.

### الخطر #5 — F19 + F23 (P2): حمل UI كل 500ms في OnGameWatch + موثوقية تقارير الـ crash
**الوضع:** (أ) `OnGameWatch/IsGameProcess` (`MainWindow.Logic.cs:2084-2105, 1949-2027`) ما زال على خيط UI كل 500ms: `Process.GetProcessById` + `MainModule.FileName` + تخصيص ~60-90 string في كل نداء + قراءتا `CurrentState` (قفل `_stateLock`) — كاش F3 الجديد في `SmartAgent.cs` لا يغطي هذا المسار (ملف/نطاق مختلف). (ب) `Program.cs:231-232`: اسم تقرير الـ crash بدقة ثانية مع `StreamWriter(path,false)` — crashان في نفس الثانية يدهسان أحدهما؛ لا retention لدليل الـ crashes؛ و`OnDispatcherException:215-219` يعلّم `e.Handled=true` فيستمر التطبيق بعد استثناء واجهة بلا إخطار.
**الأثر:** (أ) GC churn + نقاط حجب UI ثابتة (حتى لفيديو fullscreen)؛ (ب) فقدان أدلة ما بعد الـ crash في أسوأ التوقيتات (crash متسلسل).
**الإصلاح الأدنى:** (أ) cache تصنيف PID مع TTL ~2s + نقل المصفوفات إلى `static readonly` + تقليل تكرار `MainModule`؛ (ب) إضافة `DateTime.Now.Ticks`/GUID للاسم + retention (أحدث 20 ملف) + toast عند تكرار أخطاء الـ dispatcher.

### بنود ثانوية (لا تدخل في Top-5 لكنها يجب ألّا تُنسى عند الدمج)
F10 (شرط `IsGame:0` ميت في ToolTraining + `ExecuteTool` لا يفحص الـ preconditions)، F11 (`AiDecisionLogger` بلا rotation فعلي رغم `MAX_FILE_LINES=500`)، F12 (وعد thread-safety ناقص في `RingBuffer` — نظري حالياً)، F15/F16 (قفل ميت + كتابة غير ذرية `_lastActionTimeTicks`)، F18 (PerformanceCounters في SmartAgent بلا disposal رغم التعليق المضلل `SmartAgent.cs:7683`)، F20 (منتهٍ عملياً بتفويض `MainWindow.cs:311`)، F21 (خيط restore-event بلا إلغاء)، F22 (RealTime priority + fire-and-forget في ToolTraining)، F24 (مدمج في الخطر #1).

---

## 5) الحكم الختامي

| المحور | الحكم |
|---|---|
| تنفيذ F1–F8 المعلن في FIXES_STABILITY_LOG | **مطابق reality — 8/8 مثبت بأدلة file:line** (§1) |
| Pairing صحّة TimerResolutionManager | **سليم بنيوياً** (idempotent release، ReleaseAll في كل مسارات الإغلاق) — مع ملاحظتي sticky owners والـ ToolTraining bypass (§2، الخطر #2) |
| ترتيب الأقفال (execution/decision/rl2/state) | **لا cycle — غراف جزئي متسق** مع التحفظ المنهجي الموثق (§3) |
| جاهزية الاستقرار للنشر | **Good with conditions:** يمكن المتابعة شريطة دمج البنود §9 المؤجلة (ToolTraining timer، مسارات F2 المتبقية في WebUi، F9) قبل الاعتماد على التشغيل الطويل غير المُراقب |

*نهاية التقرير — أُنشئ هذا الملف بالقراءة فقط على المصدر؛ لم يُعدَّل أي ملف `.cs`.*