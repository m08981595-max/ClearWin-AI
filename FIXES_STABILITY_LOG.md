# FIXES_STABILITY_LOG — ClearWin 2.7.7 (fixer-stability agent)

**التاريخ:** 2026-12-10
**المرجع:** AUDIT_STABILITY_V1.md (findings F1–F24)
**النطاق:** إصلاح Priorities 1–8 المطلوبة فقط. كل تعديل موسوم في الكود بتعليق `STABILITY-FIX` مع رقم الـ finding.
**قيود احترمها التعديل:** C# 7.3 / .NET 4.7.2، بدون تغيير أي public API قائم (أُضيفت دوال جديدة فقط)، بدون بناء أو git، وبدون لمس أي ملف خارج نطاق الكتابة الحصري — **لم يُعدَّل** `SmartAgent.ToolTraining.cs`، `LocalWebBridge.cs`، `WebUiHost.cs`، `AdminHelper\**`، `ActionPolicyGate.cs`، `MainWindow.WebUi.cs`، `WebInstaller\**`، `Resources\WebUI\index.html`.

---

## 1) P0 — F1/F20: تفتت ملكية timer-resolution → مدير مركزي

**ملف جديد:** `src\TimerResolutionManager.cs`
- `internal static class TimerResolutionManager` مع دلالات `Acquire(owner, resolution100Ns)` / `Release(owner)` / `ReleaseAll()` / `IsOwnerActive(owner)` / `IsAnyActive` / `AppliedResolution`.
- عدّاد مرجعي حقيقي لكل مالك مسمّى: يُطبَّق أفضل (أصغر) طلب بين جميع الملاك النشطين، وتُستعاد القيمة الافتراضية لويندوز (15.625ms) عند تحرير آخر مالك.
- كل العمليات تحت قفل واحد ذري — لا حاجة لعلم shared غير volatile (ينهي F20).

**المواقع المحوّلة من `NtSetTimerResolution` المباشر إلى المدير:**

| ملف | موقع | المالك الجديد |
|---|---|---|
| `MainWindow.cs` | Boot stabilization (~s750) | `MainWindow.Boot` @ 5000 |
| `MainWindow.cs` | Closed handler revert (~s605) | `Release("MainWindow.Boot")` |
| `MainWindow.Logic.cs` | `ActivateGameMode` (~s1846) | `MainWindow.GameMode` @ 5000 |
| `MainWindow.Logic.cs` | `ActivateGameModeSilent` (Task.Run) (~s2223) | `MainWindow.GameMode` @ 5000 |
| `MainWindow.Logic.cs` | `RevertGameMode` timer branch (~s2424) | `Release("MainWindow.GameMode")` دائمًا (كان الفرع القديم قد يسرّب طلب 0.5ms للأبد إذا كان مالك آخر نشطًا وقت الالتقاط) |
| `MainWindow.Logic.cs` | `ToggleTimerResolution` (~s2707) | `MainWindow.Toggle` @ 5000 (يدعم التبديل ذهابًا/إيابًا عبر `IsOwnerActive`) |
| `SmartAgent.cs` | `EmergencyStopAllOptimizations` | `ReleaseAll()` |
| `SmartAgent.cs` | `ExecuteBoostGamePriority` | `SmartAgent.BoostGamePriority` @ 5000 |
| `SmartAgent.cs` | `ExecuteDesktopSmoothness` | `SmartAgent.DesktopSmoothness` @ 10000 |
| `SmartAgent.cs` | `ExecuteBalanceGameLoad` | `SmartAgent.BalanceGameLoad` @ 5000 |
| `SmartAgent.cs` | `ExecuteAggressive60FpsLock` | `SmartAgent.FpsLock` @ 5000 |
| `SmartAgent.cs` | `ApplyAdaptiveTimerResolution` | `SmartAgent.Adaptive` (Acquire في Gaming/Desktop، Release في غيرهما) |
| `SmartAgent.cs` | `ResetTimerResolution` | `ReleaseAll()` (حُذف تصفير `_timerResRefCount` الشكلي) |
| `SmartAgent.ContinuousOptimization.cs` | `SetTimerResolution` | `SmartAgent.MicroOpt` @ resolution المطلوب |

**توافق رجعي مقصود:**
- `MainWindow._timerResActive` تحوّل إلى خاصية للقراءة فقط تفوّض إلى `TimerResolutionManager.IsAnyActive` — يبقي `MainWindow.WebUi.cs:23` (خارج النطاق) يُصرَّف بلا تغيير.
- الحقول القديمة `_timerResRefCount`/`_timerResLock` في `SmartAgent.cs` أُبقيت (مع تعليق + `#pragma warning disable 0414,0169`) لأن `SmartAgent.ToolTraining.cs:819-831` (يملكه وكيل آخر) ما زال يشير إليها؛ أي نداءات tool-training ما زالت تتجاوز المدير — **بند مدمج مقترح لوكيل ToolTraining** (انظر §9).
- تصاريح P/Invoke القديمة (`SmartAgent.cs:50-51`، `MainWindow.Logic.cs:2704-2705`) أُبقيت دون مساس.

---

## 2) P0 — F2: I/O حاجب على خيط UI (ضمن الملفات النطاقية فقط)

| موقع | قبل | بعد |
|---|---|---|
| `MainWindow.Pages.cs` quick-action idx==1 (~s212) | `OptimizeRAM(); PurgeStandbyList();` على خيط UI ثم Task.Run لخطة الطاقة | الدمج داخل الـ Task.Run الموجود (RAM + power plan معًا في الخلفية) |
| `MainWindow.Pages.cs` أزرار qa (تنظيف RAM / Boost) (~s1028) | تنفيذ متزامن + `MessageBox` على خيط UI | `Task.Run` + إرجاع النتيجة عبر `Dispatcher.BeginInvoke` |
| `MainWindow.Pages.cs` زر Ping (~s1342) | `Ping.Send("8.8.8.8", 3000)` يحجب UI حتى 3 ثوانٍ | `Task.Run` + MessageBox عبر الـ dispatcher |
| `MainWindow.cs` زر tray "Boost سريع" (~s940) | `BeginInvoke(OptimizeRAM+Purge)` — ما زال على خيط UI | `Task.Run` كامل |
| `MainWindow.cs` زر "تسريع فوري" (~s1865) | متزامن + `catch { }` فارغ يبتلع الأخطاء | `Task.Run` + toast عبر الـ dispatcher + تسجيل الأخطاء فعليًا |
| `MainWindow.Logic.cs` `OnTick` scheduler RAM>85% (~s175) | `OptimizeRAM()` على خيط UI في أسوأ حالة حمل | `Task.Run` |
| `MainWindow.Logic.cs` `OnTick` autoRamClean (~s177) | نفس المشكلة | `Task.Run` |

**تأجيل مقصود (خارج النطاق):** `ExecutePrivilegedAction` 130 ثانية و`CreateClearWinRestorePoint` و`ExecuteCleanupSafe` في `MainWindow.WebUi.cs`/`AdminSessionManager.cs` — ملك وكيل الأمان (مذكورة في BRIEF بند 2).

---

## 3) P1 — F3: `_stateLock` محبوس أثناء WMI/Process I/O بطيء

`SmartAgent.cs` — `CollectSystemState`:
- **استعلام boot WMI** (`Win32_OperatingSystem.LastBootUpTime`): نُقل إلى `Task.Run` بنمط `CompareExchange(ref _bootQueryRunning,...)` نفسه المستخدم لbattery/disk/network. `AddSuggestion` آمن خيطيًا (يأخذ `_listLock` داخليًا — تحقق من `SmartAgent.Intelligence.cs:428-451`).
- **`Process.MainModule.FileName`** للعملية الأمامية: كاش حسب PID بـ TTL ثانيتين (`_fgPathCachePid/_fgPathCachePath/_fgPathCacheTime`) — بدل قراءة PE كل 500ms تحت القفل الذي يقرأ منه خيط UI كل 500ms.
- الحقول الجديدة أُضيفت بجوار `_lastBootCheckTime` (~s664-676).

---

## 4) P1 — F4: `_decisionLock` محبوس أثناء تنفيذ OS (حتى ~16 ثانية)

`SmartAgent.cs`:
- قفل جديد `_executionLock` بجوار `_decisionLock` (~s211) مع توثيق قاعدة ترتيب الأقفال: **outer = `_executionLock`، inner = `_decisionLock` (مقاطع قصيرة فقط)**.
- `Tick()`: مجموعة القرار صارت `lock (_executionLock) { AnalyzeAndDecide(); }` بدل `_decisionLock`.
- `ExecuteDecision()`: `lock (_executionLock) { ExecuteDecisionCore(d); }` بدل `_decisionLock` (إعادة دخول آمنة من مسار الـ tick؛ `Monitor` reentrant).
- **تحقق من الـ deadlock:** كل مستدعي `ExecuteDecision` (`ApprovePendingDecision:1278`، `ProcessDecisions:3504/3527`، `FpsStabilizer:249`) لا يحمل `_decisionLock` عند الاستدعاء؛ وداخل `ExecuteDecisionCore` كل أقفال الجداول (`_decisionLock:4364/4375/4386/4419`، `_journalLock`، `_listLock`)短 مقاطع جدول — فلا يوجد مسار يعكس الترتيب.
- **الأثر:** قراءات UI لـ `Stats`/`DecisionHistory` (التي كانت تُحجب حتى انتهاء سلسلة powercfg بـ `WaitForExit(10000)` + 4×1500ms) لم تعد تنتظر التنفيذ إطلاقًا.

---

## 5) P1 — F5: هشاشة الـ tick ذات الـ try الواحد

`SmartAgent.cs`:
- دالة مساعدة جديدة `RunSafe(string name, Action action)` (~s1461): try/catch مع `LogError("Tick."+name, ex)`.
- لفّت كل المجموعات: SelfTest، IdleDetection، PriorKnowledge(+TickOutcomeEvaluation+UpdateAppMode)، FramePacing، NetworkTuning، HealthScore، SelfHealth، ThermalAndLimits، IntelligenceSubsystems (8 نداءات)، AdvancedSubsystems (11 نداءً)، EliteSubsystems (10 نداءات)، RL2Maintenance، ResearchSubsystems (7)، EnterpriseSubsystems (3)، GraphSubsystems، ToolTraining، AdvancedIntelligence (4)، SavePreOptState، Decide.
- **الذيل المحصّن دائمًا** (كل جزء بـ try/catch مستقل): `ProcessDeferredWork`، speedometer + AddLogOpt، `CheckAutoRollbackTimer`، سجل الحالة. أي subsystem فاشل لم يعد يسقطآنها أبدًا.
- سلوك الإغلاق المبكر الموجود (circuit-breaker/safe-mode `return`) لم يتغير.

---

## 6) P1 — F6: سباق ترتيب الإغلاق في `Closed`

- `SmartAgent.cs`: دالة عامة جديدة `ArmKillSwitch()` (~s1471) ترفع `_killSwitchActive` دون تشغيل rollback الكامل (لكي يستدعيها MainWindow قبل مسارات الـ revert المرتبة).
- `MainWindow.cs` — أول معالج `Closed` (~s534): بعد إيقاف الـ timers مباشرة:
  1. `_agent.ArmKillSwitch()` — أي tick في الطابور/الجاري يخرج من سطره الأول (`if (_killSwitchActive) return;`).
  2. انتظار محدود (حد أقصى 3 ثوانٍ، نقرات 100ms) على `Volatile.Read(ref _agentTickBusy) == 0` حتى لا تكمل عملية تنفيذ قرار بعد الـ revert.
  3. ثم مسارات الـ revert القائمة كما هي (RestoreGameProcessPriorities → SetMode(Off) → RestoreFramePacing/NetworkTuning/Registry)، ومعالج `Closed` الثاني يقوم بالتراجع الكامل + `_agent.Stop()` (الذي يرفع KillSwitch أيضًا ويصدر `ReleaseAll()` عبر المدير الجديد).
- النتيجة: الترتيب صار kill-switch → انتظار الـ tick → revert → Stop → Exit، بدل revert أثناء tick جارٍ ثم kill-switch متأخر.

---

## 7) P1 — F7: جداول RL2 بلا سقف كامل

`SmartAgent.RL2.cs`:
- دالة موحدة `EnsureStateCapacityLocked(stateKey)`: تتخطى إذا كانت الحالة موجودة في الجداول الأربعة، وإلا تُنفّذ eviction حتى تنزل **كل** الجداول تحت `RL2_MAX_STATES=400` (مع حارس حل ضد looping لا نهائي).
- `EvictColdestState` صارت تفحص **اتحاد مفاتيح الجداول الأربعة** (كانت تفحص `_stateQ` فقط — صفوف `_stateQB` يتيمة من تحديث Double-Q جهة B كانت مستحيلة الإزالة).
- طُبّقت الحراسة في كل منشئ صفوف: `SetStateQValue`، `SetStateQBValue`، إنشاء visits في `RecordRLExperience`، إنشاء target في `UpdateStateQTargets`، وبداية `SeedStateQValue`.
- `LoadRL2Data`: أُعيد الترتيب ليُنشأ صف الـ visits (بزيارته المحمَّلة ≥1) **قبل** صفوف Q/QB/Target — حتى لا能把 حالة حمِّلت للتو تُختار sebagai "أبرد حالة" وتُطرد أثناء التحميل. حد `break` عند 400 حالة أُبقي.

---

## 8) P1 — F8: `OverlayWindow.CleanAllWorkingSets` بلا حراس

`OverlayWindow.cs` (~s658):
- **حارس لعبة:** إذا كان `IsLikelyGameForeground()` → تأجيل كامل مع رسالة حالة (نفس نمط `PurgeStandbyList` المجاور) — الزر يظهر أصلًا أثناء اللعب، فكان أسوأ مسار يقطع working sets للعبة التي يحميها.
- **Blacklist مطابقة للتنفيذ المركزي:** تخطي `SmartAgent.SYSTEM_PROCESSES` (عامة static)، عملية ClearWin نفسها، PID≤4، والعملية الأمامية (fgPid).
- تسجيل عدد العمليات التي قُصّت بعد التنفيذ للـ audit.
- `GC.Collect` الثلاثي أُبقي (المنادي يستدعي الدالة أصلًا داخل `Task.Factory.StartNew` — خارج خيط UI).
- **ملاحظة:** `OverlayControls.cs:84-100` يكرر النمط نفسه (مع حارس `IsLikelyGameForeground` جزئي) — خارج نطاق الكتابة هذا، يُترك لقرار الدمج.

---

## 9) بنود مؤجلة عمدًا (خارج النطاق أو تتطلب ملكًا آخر)

1. **`SmartAgent.ToolTraining.cs:819-831`** (وكيل آخر): ما زال يستدعي `NtSetTimerResolution` المباشر تحت `_timerResLock` القديم ويزيد `_timerResRefCount`. الحقول أُبقيت متوافقة compilation. **الاقتراح للدمج:** استبدال الكتلة بـ `TimerResolutionManager.Acquire("ToolTraining", resolution)` وحذف الاعتماد على العداد القديم.
2. **F9 (جلسة AdminHelper timeout/orphan)** — `AdminSessionManager.cs` خارج النطاق (وكيل الأمان/الدمج).
3. **F2 المتبقي** (`ExecutePrivilegedAction`/`CreateClearWinRestorePoint`/`ExecuteCleanupSafe` على خيط UI) — في `MainWindow.WebUi.cs` (خارج النطاق).
4. **F10–F24 (P2)** — لم تُطلب في أولويات هذه المهمة؛ لم تُلمس (RingBuffer، AiDecisionLogger rotation، AiPersistentMemory atomic write، OnDecision تحت القفل، FrameTimeTracker، FpsStabilizer._lastActionTimeTicks، tweak-eval race، disposal عدادات SmartAgent، OnGameWatch caching، restore-event thread، ToolTraining RealTime/fire-and-forget، crash report naming، AdminSessionManager catch تنظيف).
5. **توحيد تنفيذات RAM-trim الستة** (F8 الكامل): أُصلح أخطر مسار (OverlayWindow) فقط؛ التوحيد المعماري الكامل (wrapper مركزي) يتطلب تعديل ToolTraining/AdminHelper — يُترك لقرارlead.
6. لم يُحدَّث `MEMORY.md` من هذا الوكيل تفاديًا لتعارض الكتابة مع الوكلاء المتزامنين — يُدمج في سجل lead.

---

## 10) ملاحظة تكامل — مسار `__clearWinToken` / LocalWebBridge

أزال وكيل الأمان حقن `__clearWinToken` من `LocalWebBridge.cs`. **لا يوجد أي تداخل مع تعديلات الاستقرار:** هذا التعديل لم يمس `LocalWebBridge.cs` ولا `WebUiHost.cs` ولا `MainWindow.WebUi.cs` (كلها خارج نطاق الكتابة الحصري)، ولا يعتمد أيًا من إصلاحاتي على التوكن أو قناة HTTP المحلية. تغييرات وكيل الأمان/الواجهة لا تمس أيًا من مسارات F1–F8 المنفذة هنا.

---

## 11) ملفات Modification

| ملف | نوع التغيير |
|---|---|
| `src\TimerResolutionManager.cs` | **جديد** (الفئة الوحيدة المسموح إنشاؤها) |
| `src\SmartAgent.cs` | F1 (7 مواقع)، F3 (كاشان)، F4 (قفل + موقعان)، F5 (RunSafe + إعادة هيكلة Tick)، F6 (ArmKillSwitch) |
| `src\SmartAgent.RL2.cs` | F7 (capacity guard + eviction اتحاد + ترتيب التحميل) |
| `src\SmartAgent.ContinuousOptimization.cs` | F1 (تحويل SetTimerResolution) |
| `src\MainWindow.cs` | F1 (خاصية + boot + Closed revert)، F2 (زران)، F6 (ترتيب الإغلاق) |
| `src\MainWindow.Logic.cs` | F1 (4 مواقع)، F2 (OnTick×2) |
| `src\MainWindow.Pages.cs` | F2 (3 مسارات أزرار) |
| `src\OverlayWindow.cs` | F8 (حراس CleanAllWorkingSets) |

*لم يُشغَّل أي بناء أو git conforme للقيود. كل تعديل قابل للرجوع: ابحث عن `STABILITY-FIX` في الكود المصدري.*