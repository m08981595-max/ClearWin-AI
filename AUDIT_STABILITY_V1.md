# تقرير تدقيق الاستقرار والموثوقية — ClearWin 2.7.7 (AUDIT_STABILITY_V1)

**التاريخ:** 2026-12-10
**النطاق:** `src\SmartAgent*.cs` (tick loop، الأقفال `_stateLock`/`_decisionLock`/`_listLock`/`_rl2Lock`/`_timerResLock`، replay buffers، جداول RL، WMI/PerformanceCounters)، `src\MainWindow*.cs` (DispatcherTimers، الـ Dispatcher marshaling، ترتيب الإغلاق في `Closed`)، `FrameTimeTracker.cs`، `FpsStabilizer.cs`، `RingBuffer.cs`، `ClearWinAuditLogger.cs`، `AiPersistentMemory.cs`، `AiDecisionLogger.cs`، `AdminSessionManager.cs` + `AdminHelper\AdminHelperProgram.cs`، `OverlayWindow.cs`/`OverlayControls.cs`، `Program.cs`، `LocalWebBridge.cs`، `WebUiHost.cs`.
**المنهجية:** قراءة وتحليل مباشر لكود المصدر الفعلي (grep + read)؛ كل finding مرفق برقم سطر تم التحقق منه يدوياً. لم يتم تعديل أي ملف مصدري. لم يُشغَّل graphify (غير مثبت حسب تعليمات المهمة).

**ملاحظة ترميز:** مصطلحات مثل P0/P1/P2 وlock وtick تُركت بالإنجليزية للتقنية.

---

## 1) جدول الملخص التنفيذي (Executive Summary)

| # | Severity | العنوان | الموقع الرئيسي | الإصلاح المقترح (سطر واحد) |
|---|----------|---------|----------------|----------------------------|
| F1 | **P0** | تفتت ملكية timer-resolution عبر 4 ملاك مستقلين + ref-count شكلي (يزداد ولا ينقص أبداً) | `SmartAgent.cs:303-304, 4756, 4854, 6565-6610`؛ `SmartAgent.ToolTraining.cs:815-827`؛ `SmartAgent.ContinuousOptimization.cs:195-205`؛ `MainWindow.Logic.cs:1845, 2220, 2699-2723` | ملكية موحّدة: `TimerResolutionOwner` singleton واحد ref-counted (acquire/release) وكل المدخلات تمر عبره فقط |
| F2 | **P0** | I/O حاجز على خيط UI: `ExecutePrivilegedAction` (حتى 130 ثانية) و`CreateClearWinRestorePoint` و`Ping.Send` تُستدعى من معالجات أزرار/رسائل WebView على خيط الواجهة | `MainWindow.WebUi.cs:402, 425, 444`؛ `MainWindow.Pages.cs:1342, 1027, 1030`؛ `MainWindow.cs:1821-1830`؛ `AdminSessionManager.cs:300-402` | لفّ كل استدعاء حرج في `Task.Run` + إرجاع النتيجة عبر `Dispatcher.BeginInvoke`؛ ومنع `ExecutePrivilegedAction` من العمل على خيط UI صراحةً |
| F3 | **P1** | `CollectSystemState` يعمل تحت `lock (_stateLock)` بينما ينفّذ استعلامات WMI متزامنة (LastBootUpTime) و`Process.MainModule` وvendor GPU SDK — وخيط UI يقرأ `CurrentState` كل 500ms على نفس القفل → تجميد واجهة محتمل عند خلل WMI | `SmartAgent.cs:1454, 1459-1463, 2100-2117, 1891-1898, 1821, 919-927`؛ `MainWindow.Logic.cs:740, 2020-2021` | نقل استعلامات WMI/foreground إلى خلفيات مؤقتة (نمط battery/disk/network الموجود في `SmartAgent.cs:1972-1998`) خارج `_stateLock` |
| F4 | **P1** | `ExecuteDecisionCore` ينفّذ حتى 5 عمليات `powercfg.exe` مع `WaitForExit` (10s + 4×1.5s) داخل `lock (_decisionLock)` — أي قراءة UI لـ `Stats`/تأكيد قرار تُحجب حتى ~16 ثانية | `SmartAgent.cs:1648-1651, 3938, 5238-5284, 983-996` | فصل قفل التنفيذ عن قفل الجداول: تنفيذ decisions على طابور خلفية بقفل execution خاص، وعدم حبس `_decisionLock` أثناء OS calls |
| F5 | **P1** | استثناء واحد في أي تحت-نظام غير محمي في `Tick()` يُسقط بقية جسم الـ tick بالكامل — بما في ذلك `ProcessDeferredWork` و`CheckAutoRollbackTimer` → أي degradation بلا rollback | `SmartAgent.cs:1437-1671` (catch واحد في 1671)، النداءات غير المحمية 1514-1647 | لكل subsystem call نطاق `try/catch` خاص (أو `RunAnalyzer` موحّد لكل الـ cycles) بحيث لا يتجاوز فشل واحد نهاية الـ tick |
| F6 | **P1** | سباق ترتيب الإغلاق: مسارات الـ revert في `Closed` تعمل بينما tick قيد التنفيذ؛ `_killSwitchActive` لا يُفعَّل إلا في `Stop()` التي تجري **بعد** الـ revert → قد يُعيد المحرك ضبط النظام بعد الخروج | `MainWindow.cs:530-648` (578-592)؛ `SmartAgent.cs:7534-7541`؛ `MainWindow.Logic.cs:764-778` | تفعيل kill-switch/pause أولاً، ثم انتظار تخلّص `_agentTickBusy`، ثم الـ revert، وأخيراً `Stop()` مع saves مؤقتة زمنياً |
| F7 | **P1** | جداول RL2 المساعدة (`_stateQB`/`_stateVisits`/`_stateQTarget`) بلا سقف eviction (السقف 400 يطبَّق على `_stateQ` فقط) → نمو ذاكرة تراكمي في الجلسات الطويلة | `SmartAgent.RL2.cs:195-247, 319-327, 413-429, 24` | تطبيق نفس فحص `RL2_MAX_STATES`+eviction في كل الـ setters الأربعة، وإنشاء صفوف visits قبل تحديث Q |
| F8 | **P1** | 6 تنفيذات متمايزة لـ RAM-trim/standby-purge بملامات أمان مختلفة؛ أخطرها `OverlayWindow.CleanAllWorkingSets` يقطع working sets **كل** العمليات بلا blacklist ولا حارس لعبة | `MainWindow.Logic.cs:2558-2587, 2630-2659`؛ `SmartAgent.cs:4495-4560`؛ `SmartAgent.ToolTraining.cs:719-766`؛ `OverlayWindow.cs:658-675, 262-280`؛ `OverlayControls.cs:84-100`؛ `AdminHelperProgram.cs:469-503` | توحيد التنفيذ في دالة واحدة مركزية (نمط `ExecutePurgeStandby` الموجود) مع blacklist + حارس IsGame، والباقي يستدعيها |
| F9 | **P1** | فجوة إعادة اتصال الجلسة الإدارية: عند timeout يُهدم `_pipeClient` بينما `ReadLineAsync` معلق، ولا يُقتل الـ helper المرتفع (يتيم حتى خروج التطبيق)، ولا يوجد reconnect — كل الإجراءات المتمتزة تفشل بـ NOT_CONNECTED حتى رفع صلاحيات جديد | `AdminSessionManager.cs:349-402` (353-373)؛ `AdminHelperProgram.cs:100-139` | في مسار timeout: إلغاء قارئ الـ pipe + `proc.Kill()` + جلسة إعادة اتصال تلقائية (re-elevate with backoff) أو على الأقل إشعار المستخدم صراحةً |
| F10 | P2 | `CheckToolPreConditions` لا يفرض أبداً شرط `IsGame: 0` (يفحص `threshold == 1` فقط)، و`ExecuteTool` لا يستدعي الفحص أصلاً → أدوات desktop مقصود بها عدم العمل أثناء اللعب قد تُنفَّذ أثناءه | `SmartAgent.ToolTraining.cs:1143-1162` (1156)، 377، 393، 467-515 | إضافة `if (key == "isgame" && threshold == 0 && _currentState.IsGame) return false;` واستدعاء الفحص داخل `ExecuteTool` قبل التنفيذ |
| F11 | P2 | `AiDecisionLogger` يعلن `MAX_FILE_LINES = 500` لكن لا يقص ملف JSONL أبداً — نمو غير محدود (بإيقاع القرارات) + كتابة ملف متزامنة تحت قفل عام | `AiDecisionLogger.cs:58-59, 139-155` | تنفيذ rotation فعلي (قص إلى آخر N سطر أو حجم) مثل `ClearWinAuditLogger.RotateIfNeeded` |
| F12 | P2 | `RingBuffer` في الوضع thread-safe لا يحمي الـ indexer ولا `GetEnumerator`، والتعليق يوثّق `CopyToArray()` غير الموجود — advertise أمان خيوط غير مكتمل (لا يستخدمه أحد بـ threadSafe حالياً) | `RingBuffer.cs:19-21, 46, 75-85, 142-146` | أخذ `_sync` في الـ indexer/enumeration عند `_threadSafe` أو إزالة وعد الأمان وتصحيح التوثيق |
| F13 | P2 | `AiPersistentMemory.Save` يمسح الملف الأصلي ثم ينقل `.tmp` (نافذة crash تفقد مخزن 3000 سجل) + كتابة ملف كامل متزامنة تحت `_fileLock` على خيط المستدعي | `AiPersistentMemory.cs:209-242` (235-237) | كتابة `.tmp` ثم `File.Replace(tmp, path, true)` atomically، وتقليل حجم الدورة أو النقطة Zamanية |
| F14 | P2 | callbacks تحت أقفال: `OnDecision` يُطلق داخل `_decisionLock` وينفذ `AiPersistentMemory.Record` (كتابة ملف محتملة) → إطالة مدة حبس القفل على أقراص بطيئة | `SmartAgent.cs:1648-1651, 3511, 3534`؛ `MainWindow.AI.cs:1550-1567`؛ `MainWindow.Memory.cs:140-154` | إطلاق أحداث الـ UI/notification خارج `_decisionLock` (نمط `AddLog` في `SmartAgent.cs:5966-5968`) |
| F15 | P2 | `FrameTimeTracker`: حقل `_lock` ميت (لا يُستخدم)، والاشتراك في `CompositionTarget.Rendering` (حدث static) يتم في الـ constructor قبل `Start()` | `FrameTimeTracker.cs:29, 45-53, 93-123` | حذف `_lock` أو استخدامه فعلياً؛ نقل الاشتراك إلى `Start()` والفك في `Stop()/Dispose()` |
| F16 | P2 | `FpsStabilizer._lastActionTimeTicks` يُكتب بـ `=` عادي (غير ذري) بينما يقرأه الآخرون بـ `Interlocked.Read` → قراءة متقطعة على 32-bit وأخطاء cooldown محتملة | `FpsStabilizer.cs:397, 413` مقابل 249, 391, 517 | استخدام `Interlocked.Exchange(ref _lastActionTimeTicks, now.Ticks)` عند الكتابة |
| F17 | P2 | حالة tweak-evaluation أحادية الخانة (`_tweakEvalArmed/_tweakEvalScript` والـ baselines) بلا مزامنة بين خيط UI (Begin) وخيط threadpool (Evaluate) → tweakان متداخلان يفسدان rewarded RL signal | `SmartAgent.cs:6220-6333` | حماية حالة التقييم بقفل خاص أو رفضBegin أثناء وجود تقييم جارٍ (CompareExchange like `_isTrainingInProgress`) |
| F18 | P2 | `SmartAgent.Stop()` لا يصرف PerformanceCounters التي أنشأها (`_cpuLoadPc`/`_gpuUtilPc`/`_thermalCounters`) رغم تعليق يقول "Dispose PerformanceCounter to prevent handle leak" | `SmartAgent.cs:7534-7580` (7543)، 279، 283، 1071، 1770-1775، 1834-1838 | إضافة disposal فعلية في `Stop()`/finalizer أو تصحيح التعليق وإضافة `Dispose()` صريح |
| F19 | P2 | `OnGameWatch`/`IsGameProcess` على خيط UI كل 500ms: `Process.GetProcessById` + `MainModule.FileName` (بطيء/يرمي استثناءات) + تخصيص مصفوفتي ~60 string كل نداء + قراءة `CurrentState` (قفل `_stateLock`) | `MainWindow.Logic.cs:2084-2105, 1949-2027` (1960-1963, 2020-2021) | عمل cache نتيجة تصنيف العملية حسب PID لالتقاطات قصيرة، ونقل `MainModule` إلى مسار خلفي، وتقليل تكرار الـ 500ms |
| F20 | P2 | `ActivateGameModeSilent` يكتب `_timerResActive` (bool غير volatile) من خيط الخلفية بينما الـ UI يقرأه/يكتبه (toggle + Closed + baseline snapshot) → قراءات قديمة وتداخل مع F1 | `MainWindow.Logic.cs:2215-2223` (2220)، 2703-2718، `MainWindow.cs:578`، 2271 | جعله `volatile`/Interlocked كجزء من ملكية F1 الموحدة |
| F21 | P2 | `StartRestoreEventListener`: خيط `while(true)` بلا آلية إلغاء (WaitOne بلا timeout) — لا يتوقف إلا بموت العملية | `MainWindow.cs:657-682` | إضافة shutdown event/`CancellationToken` و`WaitOne(timeout)` مع فحص العلم |
| F22 | P2 | `EmergencyThrottle` يرفع عملية الأمامية إلى `RealTime` (يجوَع threads نظام حرجة)، و`SetProcessPriority` يفشل بصمت مع أسماء العرض مثل "PUBG Mobile (GameLoop)"؛ `SwitchPowerPlan`/`UnparkAllCores` fire-and-forget بلا تحقق exit code | `SmartAgent.ToolTraining.cs:848-858, 768-785, 829-846` | استبدال RealTime بـ High، واستخدام PID بدل الاسم، والتحقق من `ExitCode` مع log عند الفشل |
| F23 | P2 | crash reports: اسم الملف بدقة ثانية مع `StreamWriter(path, false)` (تراكب يضيع تقرير)، ودليل `%LOCALAPPDATA%\ClearWin\crashes` بلا تنظيف أبداً؛ و`OnDispatcherException` يعلّم `e.Handled = true` فيستمر التطبيق بعد استثناء واجهة | `Program.cs:227-249` (231-232)، 104-105، 215-219 | إضافة ticks/GUID للاسم + سياسة retention (أحدث N ملف) + التفكير في إظهار تحذير للمستخدم عند تكرار أخطاء الـ dispatcher |
| F24 | P2 | `RequestAdminElevationAsync`: في `catch` العام لا يُصرَّف الـ pipe client ولا تُقتل عملية الـ helper التي بدأت → تسريب handle/process عند فشل منتصف handshake | `AdminSessionManager.cs:224-233` (مقارنة بمسارَي 176-177 و192-193 التي تنظف) | إضافة تنظيف متماثل في الـ catch العام (dispose client + kill proc) |

---

## 2) التحقق من مرشحي P0 السابقين (تأكيد/دحض بأدلة الكود)

### 2.1 تكرار تنفيذي OptimizeRAM / PurgeStandbyList — **مؤكد (F8)**

توجد ستة مسارات تنفيذ متمايزة لنفس "الإجراء المنطقي" بملامات أمان مختلفة:

1. `MainWindow.Logic.cs:2558-2587` — `OptimizeRAM()`: يمسح process كله ثم ينفذ `EmptyWorkingSet` **فقط** لـ 9 أسماء آمنة (chrome/msedge/firefox/discord/spotify/teams/slack/zoom/skype) مع blacklist ضمني. له حارس لعبة غير مباشر (لا يفحص IsGame).
2. `MainWindow.Logic.cs:2630-2659` — `PurgeStandbyList()`: **به حارس IsGame صريح** (سطر 2634) + `RtlAdjustPrivilege(19)` + flush modified list (cmd=3) قبل purge (cmd=4).
3. `SmartAgent.cs:4495-4529` — `ExecuteCleanProcesses(patterns)`: يستخدم cached processes ويتخطى PID≤4 والـ foreground pid و`SYSTEM_PROCESSES`.
4. `SmartAgent.cs:4537-4560` — `ExecutePurgeStandby()`: **به حارس IsGame مركزي** (سطر 4542) + fallback إلى `ExecuteMemoryClean` عند فشل NtSetSystemInformation.
5. `SmartAgent.ToolTraining.cs:719-766` — `CleanAllProcessWorkingSets()` (كل ما ليس في SYSTEM_PROCESSES)، `CleanForegroundWorkingSet()`، و`PurgeStandbyList()` (سطر 755-766) **بدون أي حارس IsGame وبدون RtlAdjustPrivilege وبدون فحص نتيجة** — تنفيذ مكرر ضعيف الأمان.
6. `OverlayWindow.cs:658-675` — `CleanAllWorkingSets()`: يمسح **كل** العمليات بلا blacklist بلا استثناء (ولا حارس لعبة؛ حارس `PurgeStandbyList` في 640-646 موجود لكن الـ trim نفسه غير محمي)، + `GC.Collect/WaitForPendingFinalizers` على الخيط المستدعي. `OverlayControls.cs:84-100` يكرر النمط نفسه (مع حارس `IsLikelyGameForeground` عند 88/95/162).
7. `AdminHelper\AdminHelperProgram.cs:469-503` — `ExecutePurgeStandby(reqId)`: في عملية منفصلة مرتفعة الصلاحيات، **لا تعرف سياق اللعبة** إطلاقاً — يمكن للـ Web UI استدعاءها أثناء تشغيل لعبة fullscreen.

**الأثر:** نفس زر "تنظيف RAM" يتصرف بشكل مختلف كلياً حسب نقطة الدخول (whitelist ضيق مقابل trim شامل)، والمسارات 5/6/7 يمكن أن تقطع working sets لألعاب/عمليات نظام حرجة → micro-stutter وdegradation يظهر كأعطال غامضة.
**الإصلاح الأدنى:** جعل `SmartAgent.ExecutePurgeStandby` (4537) و`ExecuteCleanProcesses` (4495) هي التنفيذ المرجعي الوحيد، وتحويل بقية المسارات إلى استدعاءات مفوضة لها (مع تمرير سياق IsGame)، وحذف التكرارات أو جعلها wrappers.

### 2.2 "Missing IsGame guard in ExecutePurgeStandby" — **دحض جزئي (الادعاء غير دقيق بصيغته المطلقة)**

- `SmartAgent.ExecutePurgeStandby` **به** الحارس: `SmartAgent.cs:4540-4542` («Central safety gate: never evict the standby list while a game is active»). كذلك `ExecuteFlushModifiedList` (4586) و`ExecuteAggressiveMemoryClean` (4605) و`ExecuteDeepMemoryCompaction` (4654) جميعها مفحوصة.
- `MainWindow.Logic.PurgeStandbyList` **به** الحارس (2634)، و`OverlayControls.PurgeStandbyList` (162) و`OverlayWindow.PurgeStandbyList` (642) محميان بـ `IsLikelyGameForeground`.
- مسار FpsStabilizer محمي طبقتين: `SmartAgent.FpsStabilizer.cs:228-233` (حظر CleanMemory/PurgeStandby أثناء اللعبة) + الحارس المركزي.
- **لكن** الحارس غير موجود في: `SmartAgent.ToolTraining.cs:755-766` (latently reachable — `ExecuteTool` يُستدعى حالياً من UnitTests فقط حسب grep، وهو P2 دفاعي لا P0)، و`AdminHelperProgram.cs:469` (reachable من Web UI أثناء اللعب)، و`OverlayWindow.CleanAllWorkingSets` (658) الذي هو trim وليس purge لكنه الأخطر عملياً لأنه بلا أي حارس (F8).

**الخلاصة:** المرشح Previous P0 "ExecutePurgeStandby بلا حارس" **مدحوض** بالنسبة للمركزية في `SmartAgent.cs`، but التكرارات الجانبية (ToolTraining/AdminHelper/OverlayWindow-trim) هي المشكلة الحقيقية وتُصنف P1 تحت F8.

### 2.3 تفتت ref-counting لـ timer-resolution — **مؤكد (F1)**

الأدلة:

- **المالك الأول (MainWindow):** `bool _timerResActive` (`MainWindow.cs:307`)؛ يُضبط عند الإقلاع `MainWindow.cs:725-726`، وعند دخول/خروج game mode `MainWindow.Logic.cs:1845, 2220, 2271, 2424-2427`، وtoggle يدوي `MainWindow.Logic.cs:2699-2723`، وrevert عند الخروج `MainWindow.cs:578`. لا يوجد قفل ولا ref-count — bool واحد مشترك بين خيوط متعددة (انظر F20 لسباق `2220`).
- **المالك الثاني (SmartAgent):** `_timerResLock` + `_timerResRefCount` (`SmartAgent.cs:303-304`). `ApplyAdaptiveTimerResolution` (6565-6596) و`ResetTimerResolution` (6598-6610) يستخدمان القفل، لكن **الـ ref-count يُرفع فقط ولا يُنقص أبداً**: `SmartAgent.ToolTraining.cs:819-824` و`SmartAgent.ContinuousOptimization.cs:199-205` كلاهما `_timerResRefCount++`، والوحيد الذي يلمسه هو التصفير في `ResetTimerResolution` (`SmartAgent.cs:6604`). أي أن العداد شكلي (write-only) ولا يعبّر عن أي حالة ملكية حقيقية.
- **نداءات تتجاوز القفل والعداد كلياً:** `SmartAgent.cs:4756` (BoostGamePriority أثناء اللعبة)، `SmartAgent.cs:4854` (ExecuteDesktopSmoothness)، `SmartAgent.cs:5029, 5124` (مسارات أخرى)، `SmartAgent.cs:1345` (EmergencyStop) — كلها `NtSetTimerResolution` مباشرة بدون `_timerResLock`.
- **المالك الثالث/الرابع:** `SmartAgent.ContinuousOptimization.cs:177-205` (micro-opt `TimerResolution`) و`SmartAgent.ToolTraining.cs:637-645, 855` (أوامر tools).

**الأثر:** مورد system-wide واحد (global timer resolution) يديره أربعة ملاك بلا تنسيق: game mode يضبط 0.5ms ثم أي action desktop أو toggle المستخدم قد يحرره أثناء اللعب (stutter)، أو العكس (0.5ms دائم → استنزاف بطارية). عند الخروج يوجد تغطية جزئية (`MainWindow.cs:578` للراية، و`Stop()→ResetTimerResolution` في `SmartAgent.cs:7541`)، لكن ترتيب الإغلاق (F6) قد يجعل نداءات tick جارية تعيد الضبط بعد الـ revert.
**الإصلاح الأدنى:** singleton واحد `TimerResolutionManager.Acquire(owner)/Release(owner)` ref-counted؛ كل الاستدعاءات الستة أعلاه تمر عبره؛ لا `NtSetTimerResolution` مباشر في أي مسار آخر.

---

## 3) تفاصيل الـ Findings

### F1 — P0 — تفتت ملكية timer-resolution (انظر 2.3 أعلاه)

- **Location:** `src\SmartAgent.cs:303-304, 1345, 4756, 4854, 5029, 5124, 6565-6610, 7541`؛ `src\SmartAgent.ToolTraining.cs:815-827`؛ `src\SmartAgent.ContinuousOptimization.cs:195-205`؛ `src\MainWindow.cs:307, 578, 725-726`؛ `src\MainWindow.Logic.cs:1845, 2220, 2271, 2424-2427, 2696-2723`.
- **Root cause:** تصميم history-driven حيث أضاف كل مسار (game mode، desktop smoothness، tools، training، micro-opts) نداء `NtSetTimerResolution` الخاص به مع علم حالة خاص به، بدل ملكية مركزية ref-counted.
- **Impact:** تذبذب global timer resolution أثناء اللعب/سطح المكتب (micro-stutter أو استنزاف بطارية)، ref-count ميت يعطي وهم الأمان، وسباقات cross-thread على `_timerResActive` غير الـ volatile (F20).
- **Minimal fix:** `TimerResolutionManager` singletonref-counted؛ تحويل كل المواقع التسعة أعلاه إلى `Acquire/Release`؛ حذف `_timerResActive` و`_timerResRefCount` واستبداليهما بحالة المدير.

### F2 — P0 — Blocking I/O على خيط UI

- **Location:**
  - `MainWindow.WebUi.cs:444` — `Dispatcher.Invoke` ( متزامن) داخل `HandleWebUiAction` الذي يعمل على خيط UI أصلاً (via `WebUiHost.cs:431` و`LocalWebBridge.cs:324`)؛ الفرع `network.flush-dns` (391-407) يستدعي `TryFlushDnsVerified` (402) التي عندما يكون الـ admin session متصلاً تمر إلى `AdminSessionManager.ExecutePrivilegedAction` (`MainWindow.Pages.cs:1676-1685`) بحجب **حتى 130 ثانية** (`AdminSessionManager.cs:300, 353`) على خيط UI → تجميد كامل للواجهة.
  - `MainWindow.WebUi.cs:425` — `CreateClearWinRestorePoint` على خيط UI (إنشاء نقطة استعادة عبر WMI/PowerShell قد يستغرق 30-120 ثانية؛ الكود نفسه يعترف بذلك في `SmartAgent.cs:6196` «Run in background to prevent 30-120 second UI lockup»).
  - `MainWindow.Pages.cs:1342` — `new Ping().Send("8.8.8.8", 3000)` متزامن داخل MouseDown → حجب حتى 3 ثوانٍ.
  - `MainWindow.Pages.cs:1027, 1030, 214-215` و`MainWindow.cs:916, 1821-1830` و`MainWindow.AI.cs:3268-3281` — `OptimizeRAM()` (enumeration لكل العمليات + `EmptyWorkingSet` لكل منها، `MainWindow.Logic.cs:2558-2587`) + `PurgeStandbyList()` مباشرة على خيط UI؛ الأسوأ أن `MainWindow.cs:1829` يبتلع الاستثناءات بـ `catch { }` فارغ.
  - `MainWindow.Logic.cs:175-177` — الـ auto-scheduler في `OnTick` (خيط UI، كل 500ms) يستدعي `OptimizeRAM()` عندما RAM>85% — أي أن أسوأ حالة حمل هي بالضبط الحالة التي تجمد الواجهة.
  - `OverlayControls.cs:89-90, 96-97` — trim شامل + `GC.Collect()` + `GC.WaitForPendingFinalizers()` على خيط UI للـ overlay.
  - `MainWindow.WebUi.cs:472` — `ExecuteCleanupSafe` (حذف ملفات) على خيط UI.
- **Root cause:** عدم انضباط في قاعدة "لا I/O حاجز على Dispatcher"؛ بعض المسارات (Pages quick actions 227-235، 1304-1316، WebUi health:restore-point 1495-1513) ملفوفة بـ `Task.Run` بشكل صحيح، وأخرى لا.
- **Impact:** تجميد الواجهة (Not Responding) لثوانٍ إلى دقيقتين؛ المستخدم قد يقتل العملية → crash-un-clean exit → journal recovery عند الإقلاع التالي.
- **Minimal fix:** كل مسارات الأزرار/WebUi التي تنفذ OS calls تُلف في `Task.Run` وتعرض النتيجة عبر `Dispatcher.BeginInvoke` (النمط الموجود في `MainWindow.Pages.cs:227-235`)؛ وإضافة assert صريح `Debug.Assert(!Dispatcher.CheckAccess())` في مدخلات `ExecutePrivilegedAction` الحساسة.

### F3 — P1 — `_stateLock` محبوس أثناء WMI/Process I/O بطيء while الـ UI يقرأ على نفس القفل

- **Location:** `SmartAgent.cs:1454` و`1459-1463` (`lock (_stateLock) { CollectSystemState(); }`)؛ داخل `CollectSystemState`: استعلام WMI متزامن `Win32_OperatingSystem.LastBootUpTime` كل 5 دقائق (`2095-2118`)، و`Process.GetProcessById` + `MainModule.FileName` (`1885-1909`)، و`GpuMonitor.ReadGpuTemperatureCelsius` vendor SDK (`1821`)، و`FindRealForegroundApp`/`FindGpuProcess`. القفل نفسه يُأخذ على خيط UI عبر خاصية `CurrentState` (`SmartAgent.cs:914-928`) التي تستدعيها `MainWindow.Logic.cs:740, 841-848, 2020-2021` كل 500ms، و`OverlayWindow`/مسارات أخرى.
- **Root cause:** الـ background queries الجيدة (battery `1970-1998`، disk `2018-2048`، network `2056-2086` بنمط `CompareExchange` + `Task.Run`) لم تُطبق على boot-time query وforeground-process resolution.
- **Impact:** عندما تكون خدمة WMI مريضة/بطيئة (شائع على أجهزة OEM)، يتوقف خيط UI على `_stateLock` حتى انتهاء استعلام WMI → تجميد قد يصل لثوانٍ طويلة؛ هذا أيضاً يضخم M1.
- **Minimal fix:** نقل استعلام boot (2095-2118) إلى `Task.Run` بنفس نمط battery query مع cache، وتقليل `MainModule.FileName` إلى استعلام مشروط (فقط عند الحاجة لتصنيف اللعبة) أو cache حسب PID.

### F4 — P1 — حبس `_decisionLock` أثناء تنفيذ OS blocking (حتى ~16 ثانية)

- **Location:** `SmartAgent.cs:1648-1651` — كل `AnalyzeAndDecide()` داخل `lock (_decisionLock)`؛ و`ProcessDecisions` → `ExecuteDecision` (`3929-3944`) يعيد نفس القفل (reentrant) ثم `ExecuteDecisionCore` (`3997+`) ينفذ actions حقيقية؛ أثقلها `ExecutePowerPlan` (`5238-5284`): `powercfg /setactive` مع `WaitForExit(10000)` + 4 أوامر `powercfg` إضافية بـ `WaitForExit(1500)` + `GetCurrentPowerPlan()` (استعلام آخر). القراء من خيط UI التي تحتاج `_decisionLock`: `Stats` (`979-997`)، `DecisionHistory` (`361-362`)، `ApprovePendingDecision` indirectly عبر `ExecuteDecision`.
- **Root cause:** استخدام قفل واحد (`_decisionLock`) للحاجتين: حماية جداول القرارات + تسلسل التنفيذ؛ التنفيذ نفسه I/O-heavy.
- **Impact:** أي تحديث UI يلمس `Stats`/تاريخ القرارات (يحدث كل tick في لوحة الـ agent) يتوقف حتى انتهاء سلسلة powercfg؛ مع helper إداري بطيء تتراكم الحجب.
- **Minimal fix:** إبقاء `_decisionLock` للنقاط فقط (queue/history/stats)، ونقل `ExecuteDecisionCore` إلى قفل `_executionLock` خاص يُشترى خارج `_decisionLock`، مع طابور تنفيذ خلفي واحد (single-consumer) كما هو موصوف في التعليق الموجود 3924-3928.

### F5 — P1 — catch موحد في `Tick()` يسقط بقية الـ tick عند أي استثناء

- **Location:** `SmartAgent.cs:1437-1678`: جسم الـ tick كله داخل `try` واحد مع `catch (Exception ex) { LogError("Tick", ex); }` في 1671. النداءات غير المحمية个股: 1514 (`InitializeWithPriorKnowledge`)، 1515 (`TickOutcomeEvaluation`)، 1522 (`ApplyFramePacing`)، 1529 (`ApplyNetworkTuning`)، 1552 (`SelfHealthCheck` — محمي داخلياً)، 1563 (`DetectNewProcesses`)، 1566-1573، 1579-1589 (10 subsystems)، 1592-1601، 1607، 1614-1620، 1627-1629، 1636، 1639 (`RunToolTrainingCycle`)، 1641-1645، 1647 (`SavePreOptState`). ما يسقط عند الاستثناء: 1653 (`ProcessDeferredWork`)، 1655-1658 (speedometer)، **1660 (`CheckAutoRollbackTimer`)**، 1661-1669 (status logs).
- **ملاحظة إيجابية جزئية:** الـ 9 analyzers محمية بـ `RunAnalyzer` (6810-6823) مع watchdog — لكن كل ما عداها مكشوف.
- **Root cause:** افتراض أن الأخطاء نادرة بما يكفي لتجاهل عزل الـ subsystems.
- **Impact:** analyzer/subsystem معطوب واحد (مثلاً `ExecutePlugins` أو `AnalyzeRootCauses`) يكرر الفشل كل tick ⇒ `CheckAutoRollbackTimer` لا يعمل أبداً ⇒ أي degradation بعد optimization يبقى بلا تراجع تلقائي، والـ deferred work يتكدس حتى السقف 50 (`SmartAgent.cs:561, 567`).
- **Minimal fix:** تحويل نهاية الـ tick (1652-1669) إلى try/catch مستقل على الأقل، والأفضل لفّ كل مجموعة subsystems بدالة `RunSafe(name, action)` واحدة.

### F6 — P1 — ترتيب الإغلاق في `Closed` وسباق الـ tick الجاري

- **Location:** `MainWindow.cs:530-558` (المعالج الأول: إيقاف الـ timers 534-536، `RestoreGameProcessPriorities` 538، `_agent.SetMode(Off)` 541، restore registry 544) و`MainWindow.cs:573-649` (المعالج الثاني: revert timer resolution 578، `RevertGameMode` 584، `EmergencyStopAllOptimizations` 585، استعادة خطة الطاقة 588، `_agent.Stop()` 592، disposal العدادات 593-596، tray، `_webUiHost.Dispose()` 636، `LocalWebBridge.Stop()` 637، `CWLog.Flush()` 638، `Application.Shutdown()` + `Environment.Exit(0)` 645-648).
- **Root cause:** إيقاف الـ `_mainTimer` يمنع `OnTick` جديدة لكن لا ينتظر الـ `Task.Run(() => _agent.Tick())` الأخيرة (`MainWindow.Logic.cs:770-778`)؛ و`_killSwitchActive` لا يُرفع إلا داخل `Stop()` (`SmartAgent.cs:7538`) التي تجري **بعد** كل عمليات الـ revert؛ ولا يوجد أي join/await لخيط الـ tick (`_agentTickBusy` يُقرأ بلا انتظار).
- **Impact:** تسلسل ممكن: revert (585-590) → tick جاري يكمل `ExecuteDecision` فيعيد ضبط خطة الطاقة/الأولويات/السجل → `Environment.Exit` يترك النظام في الحالة المعدلة. كذلك `Stop()` ينفذ 9 عمليات حفظ ملف متزامنة تحت `_saveLock` (7564-7579) على خيط UI → تأخر الإغلاق؛ و`Environment.Exit(0)` (648) يقتل أي cleanup لم يلحق.
- **Minimal fix:** في بداية `Closed`: تفعيل kill-switch عبر دالة عامة (مثل `_agent.ArmKillSwitch()`)، ثم انتظار تخلّص `_agentTickBusy` بحد زمني (مثلاً 3 ثوانٍ بـ `SpinWait`/event)، ثم الـ revert، ثم الحفظات (يفضل async/bounded)، وأخيراً Exit.

### F7 — P1 — جداول RL2 بلا سقف كامل

- **Location:** `SmartAgent.RL2.cs`: السقف `RL2_MAX_STATES = 400` (24) مفروض في `SetStateQValue` فقط (200) مع `EvictColdestState` (210-225)؛ لكن `SetStateQBValue` (238-247) ينشئ صفوف `_stateQB` بلا فحص سقف؛ و`RecordRLExperience` (319-327) ينشئ صفوف `_stateVisits` بلا سقف؛ و`UpdateStateQTargets` (413-429) ينشئ صفوف `_stateQTarget` لكل مفاتيح `_stateQ`؛ و`SeedStateQValue` (463-491) ينشئ في الجداول الثلاثة بلا سقف؛ و`LoadRL2Data` (644-652) يفحص `_stateQ.Count >= RL2_MAX_STATES` **قبل** إنشاء صفوف visits، ثم يستدعي `SetStateQValue` الذي قد ينفّذ eviction لأبرد حالة (زياراتها = 0) فتضيع حالة محمَّلة للتو.
- **Root cause:** eviction مصمم لمركزية `_stateQ` فقط بينما المفاتيح تُنشأ في أربع جداول.
- **Impact:** نمو تراكمي لـ `_stateQB`/`_stateVisits`/`_stateQTarget` مع التنوع المستمر لحالات اللعبة/التطبيق (stateKey مبني على مقاييس مستمرة quantized) في جلسات طويلة (التطبيق يعمل days حسب MEMORY.md)؛ `SaveRL2Data` (581-610) يحفظ مفاتيح `_stateQ` فقط فلا يظهر التضخم على القرص لكن RAM يستمر بالنمو.
- **Minimal fix:** نقل فحص السقف+eviction إلى دالة واحدة `EnsureStateCapacityLocked(stateKey)` تستدعى في كل الأربعة setters، وضمان إنشاء صفوف visits/target قبل أي update عند التحميل.

### F8 — P1 — تعدد تنفيذات RAM-trim/standby-purge (انظر 2.1)

- **Impact إضافي:** `OverlayWindow.CleanAllWorkingSets` (658-675) ينفذ `EmptyWorkingSet` على كل العمليات (بما فيها `dwm`/`explorer`/عمليات النظام — `Process.Handle` نفسها قد ترفع استثناءات وتُبتلع فردياً) دون blacklist ودون حارس لعبة، ويُستدعى من زر RAM/Boost في الـ overlay (262-280) الذي يظهر **أثناء** الألعاب — أي أن مساره الأسوأ هو المسار المقصود به حماية الإطارات.
- **Minimal fix:** تنفيذ مركزي واحد (يُوصى بـ `SmartAgent.ExecuteCleanProcesses` + `ExecutePurgeStandby` مع توسيع القائمة السوداء (blacklist) إلى `SYSTEM_PROCESSES` + حارس IsGame إلزامي) و wrappers توجَّه إليه من Overlay/ToolTraining/AdminHelper (الأخير عبر رسالة "game active — deferred" من التطبيق المضيف قبل الإرسال).

### F9 — P1 — فجوات جلسة AdminHelper (timeout/orphan/reconnect)

- **Location:** `AdminSessionManager.cs:300-403`. عند timeout (353-373): `readTask.Wait(timeoutMs)` يفشل → يتم dispose الـ `_pipeClient` (358) بينما `ReadLineAsync` ما زال معلقاً عليه (استثناء `ObjectDisposedException` غير مرصود على الـ task)، وتُصفَّر المراجع (359-361) لكن `_helperProcess` **لا يُقتل** → عملية مرتفعة يتيمة تبقى حية حتى `TerminateAdminSession` أو موت الوالد (watchdog في `AdminHelperProgram.cs:100-139` يعتمد `parent.WaitForExit()` — أي لن ينطفئ إلا عند خروج ClearWin نفسه). لا توجد محاولة إعادة اتصال؛ الحالة تصبح `HelperFailed` وتبقى هناك حتى طلب رفع صلاحيات جديد يدوي (`RequestAdminElevationAsync` 100-235، محمي بـ `_elevationInFlight` 103 — جيد).
- **Root cause:** مسار timeout صُمم للإيقاف أكثر من الاستئناف؛ ولا يوجد supervisor للجلسة.
- **Impact:** بعد أول timeout: كل الإجراءات المتمتزة (flush DNS عبر helper، restore point، tweak apply/undo — `MainWindow.Pages.cs:1678, 1779, 1919`) تفشل بصمت وظيفي (NOT_CONNECTED) + تسريب عملية مرتفعة + pipe مهمل.
- **Minimal fix:** في مسار timeout: `readTask` يُstage للإلغاء/الاستهلاك، وقتل `_helperProcess` صراحةً، ثم either إعادة اتصال تلقائية (إعادة تشغيل الـ helper بنفس الـ pipe إن أمكن) أو إخطار صريح في UI مع زر "إعادة تفعيل".

### F10 — P2 — شرط IsGame:0 ميت في ToolTraining

- **Location:** `SmartAgent.ToolTraining.cs:1156`: `if (key == "isgame" && threshold == 1 && !_currentState.IsGame) return false;` — لا يوجد فرع لـ `threshold == 0`. الأدوات معلنة بـ `{ "IsGame", 0 }`: "Desktop Smoothness & UI Snappiness" (377) و"Inactive Apps Memory Trimmer" (393). إضافة إلى أن `ExecuteTool` (467-515) لا يستدعي `CheckToolPreConditions` إطلاقاً (الفحص يُستخدم في التوصيات فقط)؛ و`ExecuteTool` فيه `Thread.Sleep(500)` (521) يحجب الخيط المستدعي.
- **Impact:** توصيات/تنفيذ أدوات desktop أثناء اللعب (latently — `ExecuteTool` حالياً من الاختبارات فقط، لكن أي مسار UI/WebUI مستقبلي سيرث الفجوة).
- **Minimal fix:** إضافة الفرص `threshold == 0` واستدعاء الفحص في بداية `ExecuteTool` مع إرجاع outcome محدد "SKIPPED_GAME_ACTIVE".

### F11 — P2 — AiDecisionLogger بلا rotation فعلي

- **Location:** `AiDecisionLogger.cs:59` `MAX_FILE_LINES = 500` معرّف لكنه غير مستخدم في المسار الكتابي؛ `RecordDecision` (139-155): cache محدود (142-145 — جيد) لكن `File.AppendAllText` (154) بلا حد للحجم/عدد الأسطر، تحت `_syncLock` نفسه → خيط الـ tick قد يحجب على قرص بطيء. للمقارنة الجيدة: `ClearWinAuditLogger.cs:57, 59-81, 131-136` يعمل rotation عند 5MB بشكل سليم.
- **Minimal fix:** إضافة فحص حجم/سطور بعد-append أو قبله وقص الملف (rewrite إلى آخر 500 سطر) مثل نموذج audit logger.

### F12 — P2 — RingBuffer: وعد thread-safety غير مكتمل

- **Location:** `RingBuffer.cs`: `Count`/`IsFull`/`Add`/`Clear`/`ToArray` تحترم `_sync` (46, 55, 63, 109, 125) لكن الـ indexer (75-85) و`Last`/`First` (88-105) و`GetEnumerator` (142-146) تقرأ `_head`/`_count`/`_items` بلا قفل؛ والتعليق 21 يوثّق `CopyToArray()`while الموجود اسمه `ToArray()`. grep أكد أن **لا** instantiate يستخدم `threadSafe: true` (كل المواقع الـ 16: `MainWindow.cs:69-109`, `OverlayWindow.cs:78-81`, `SmartAgent.Benchmark.cs:142`, `SmartAgent.MLModel.cs:635, 832`, `UnitTests.cs`) — أي أن الخطر نظري حالياً لأن كل buffer محصور بخيط واحد، لكن `SmartAgent.MLModel.cs:835-836` يوثق أن الـ ML يقرأ من خيط UI بينما يتدرب خيط الخلفية — والحماية هناك来自 `_mlLock` الخارجي لا من الفئة.
- **Minimal fix:** إما تفعيل الأقفال في الـ indexer/enumerator عند `_threadSafe` أو حذف الوعد من التوثيق مع الحفاظ على `ToArray()` كسبيل快照 الأمان.

### F13 — P2 — AiPersistentMemory: كتابة غير atomically + I/O متزامنة

- **Location:** `AiPersistentMemory.cs:232-238`: `File.WriteAllLines(tmp)` ثم `File.Delete(_path)` ثم `File.Move(tmp, _path)` — إذا حدث crash بين Delete وMove يفقد المخزن كله (لا `.bak` — بخلاف `ClearWinAuditLogger.cs:68-73`). و`Save` (209-242) يكتب حتى 3000 سطراً متزامناً تحت `_fileLock` على خيط المستدعي (يُستدعى من `Record` 106 الذي يعمل على خيط الـ tick عبر `MainWindow.AI.cs:1555` → `MainWindow.Memory.cs:151`)؛ الترشيد 15 ثانية (52) يخفف لكنه لا يلغي الذروة.
- **Minimal fix:** `File.Replace(tmp, _path, backupPath: true)` (يحافظ على `.bak` تلقائياً) أو كتابة ثم rename فوق ملف مؤقت مع نسخ احتياطي؛ وتفكير في نقل الحفظ إلى خيط واحد مخصص.

### F14 — P2 — OnDecision يُطلق تحت `_decisionLock`

- **Location:** سلسلة الحبس: `SmartAgent.cs:1648` → `AnalyzeAndDecide` → `ProcessDecisions` → `3511/3534: if (OnDecision != null) OnDecision(d);` → `MainWindow.AI.cs:1550-1567` → `RecordPersistentDecision` (`MainWindow.Memory.cs:140-154`) → `_aiMemory.Record` (كتابة ملف محتملة، F13). للمقارنة: `AddLog` (5963-5969) و`AddLogOpt` (5982-5987) أطلقا الـ event **خارج** القفل — النمط الصحيح موجود لكنه لم يُطبق على `OnDecision`.
- **Impact:** إطالة مدة حبس `_decisionLock` (المشترك مع F4) بمدة I/O القرص عند كل قرار.
- **Minimal fix:** تجميع الأحداث في قائمة locally وإطلاقها بعد الخروج من كل نطاقات الأقفال.

### F15 — P2 — FrameTimeTracker: قفل ميت واشتراك static event مبكر

- **Location:** `FrameTimeTracker.cs:29` `private readonly object _lock = new object();` غير مستخدم في أي مكان (لا `lock (` في الملف)؛ والـ constructor (45-53) يشترك في `CompositionTarget.Rendering` (حدث static على مستوى العملية) قبل أي `Start()`؛ `MainWindow` ينشئه في الـ constructor (`MainWindow.cs:392`) ويوقفه/يصرفه في `Closed` (`MainWindow.cs:591`) — فالـ leak مقيد بعمر العملية، لكن `OnFrame` (93-123) يكتب حقولاً غير volatile يقرأها خيط الـ tick (`MainWindow.Logic.cs:744` عبر `CurrentFps`) — على x64 القراءة ذرية لحجم double لكن بلا ترتيب ذاكرة.
- **Minimal fix:** حذف `_lock` أو تفعيله؛ نقل الاشتراك إلى `Start()`؛ ووسم الحقول المقروءة cross-thread بـ volatile أو `Thread.VolatileRead` مثل نمط `FpsStabilizer.cs:237-249`.

### F16 — P2 — كتابة غير ذرية لـ `_lastActionTimeTicks`

- **Location:** `FpsStabilizer.cs:397` و`413`: `_lastActionTimeTicks = now.Ticks;` (كتابة long عادية) بينما القراءات في `249` (`Interlocked.Read`)، `391`، `517`. على 32-bit (البناء قد يسقط إلى csc.exe legacy حسب `AiPersistentMemory.cs:47`) الكتابة غير ذرية → قراءة ممزقة → حساب cooldown خاطئ (قد يفعّل action أو يحجبه خاطئاً).
- **Minimal fix:** `Interlocked.Exchange(ref _lastActionTimeTicks, now.Ticks)` في الموقعين.

### F17 — P2 — سباق حالة tweak-evaluation أحادية الخانة

- **Location:** `SmartAgent.cs:6220-6227` (حقول الحالة)، `6232-6257` (`BeginTweakEvaluation` على خيط UI — يكتب الـ baselines والعلم)، `6262-6333` (`EvaluateExecution` يقرأها ثم بعد `await Task.Delay(5000)` و`Task.Run` يعدّل `_tweakEvalArmed` في 6332). لا قفل ولا CompareExchange. تطبيق tweakان متتابعان بسرعة (أو tweak + undo) → تقييم يلوّث reward الـ Q-table (`RecordRLExperience` 6305) بقيم نسبتها الخطأ.
- **Minimal fix:** `Interlocked.CompareExchange(ref _tweakEvalBusy, 1, 0)` في Begin مع رفض الثاني، وقراءة الحالة في Evaluate داخل نفس نطاق الذرة.

### F18 — P2 — PerformanceCounters في SmartAgent بلا disposal

- **Location:** `SmartAgent.cs:279` (`_cpuLoadPc`)، `283` (`_thermalCounters` dictionary)، `1071-1072` (إنشاء)، `1767-1780` (`_gpuCatCached`/`_gpuUtilPc`)، `1833-1838` (إنشاء counters لكل thermal zone)؛ `Stop()` (7534-7580) لا يصرف أياً منها، والتعليق في 7543 («Dispose PerformanceCounter to prevent handle leak») لا يقابله كود. `MainWindow` يصرف عداداته هو (`MainWindow.cs:593-596`) لكن عدادات الـ agent تظل معلقة حتى نهاية العملية.
- **Impact:** تسريب handles محدود (عملية واحدة) لكن التعليق المضلل يخفي الفجوة؛ الـ `_thermalCounters` غير bounded نظرياً (محدود عملياً بعدد zones).
- **Minimal fix:** إضافة `foreach dispose` لـ `_thermalCounters.Values` + `_cpuLoadPc` + `_gpuUtilPc` + `_gpuCatCached` في `Stop()` (أو `IDisposable` كامل).

### F19 — P2 — OnGameWatch/IsGameProcess: عمل ثقيل متكرر على خيط UI

- **Location:** `MainWindow.Logic.cs:2084-2105` — كل 500ms (من `OnTick` 170): عند وجود نافذة fullscreen يستدعي `IsGameProcess(fg)` (1949-2027) التي: `Process.GetProcessById` + `p.MainModule.FileName` (1960-1963 — قد يستغرق عشرات ms ويرمي استثناءات للعمليات المحمية)، وتخصص مصفوفتين من ~60 و~90 string في كل نداء (1971-1979, 2007)، وتقرأ `_agent.CurrentState` مرتين (2020-2021 → قفل `_stateLock`، انظر F3). كذلك `IsKnownGameOrEmulator` (2029-2062) تكرار `GetProcessById`.
- **Impact:** استهلاك UI ثابت + GC churn + نقاط حجب على `_stateLock` كل 500ms أثناء أي fullscreen (حتى فيديو يوتيوب fullscreen!).
- **Minimal fix:** cache تصنيف حسب PID مع TTL ~2s، ونقل المصفوفات إلى `static readonly`، وتقليل تكرار `MainModule`.

### F20 — P2 — `_timerResActive` bool غير volatile عبر الخيوط

- **Location:** كتابة من خيط الخلفية: `MainWindow.Logic.cs:2220` (داخل `Task.Run` في `ActivateGameModeSilent` 2215-2223)؛ قراءة/كتابة من خيط UI: `2703-2718` (toggle)، `MainWindow.cs:578` (Closed)، `726` (boot)؛ snapshot: `2271` (`CaptureGameModeBaseline` على UI). الحقل معرّف في `MainWindow.cs:307` بلا volatile/Interlocked.
- **Impact:** قراءات قديمة (stale) عند تزامن دخول اللعبة مع toggle المستخدم؛ يساهم في F1.
- **Minimal fix:** دمج الحقل في مدير F1 المركزي (الذي يكون ذرياً بطبيعته)؛ وحينهاختفاء هذه الفئة.

### F21 — P2 — خيط restore-event لا ينهي نفسه

- **Location:** `MainWindow.cs:657-682`: `Task.Run(() => { while (true) { _restoreEvent.WaitOne(); ... } })` — بلا cancellation flag ولا timeout على `WaitOne()`؛ `IsBackground` غير محدد صراحةً لكنه داخل Task (خيط من thread pool) — عملياً لا يمنع الإنهاء لأن `Environment.Exit(0)` (648) يقطع كل شيء، لكن أي مسار إغلاق بلا Exit (نظرياً) يترك الخيط معلقاً، و`WaitOne()` بلا timeout يعني أن Dispose للـ event (إن حدث) لن يوقظ الخيط.
- **Minimal fix:** `while (!_shutdownRequested)` + `WaitOne(1000)` مع فحص علم الإغلاق المضبوط في `Closed`.

### F22 — P2 — أدوات ToolTraining الخطيرة: RealTime priority + fire-and-forget

- **Location:** `SmartAgent.ToolTraining.cs:848-858` (`EmergencyThrottle`: `SetProcessPriority(_currentState.ActiveProcess, "RealTime")` — أولوية RealTime قد تجوَع threads النظام؛ و`ActiveProcess` قد يكون اسم عرض مثل "PUBG Mobile (GameLoop)" كما في `SmartAgent.cs:1934` فيفشل `GetProcessesByName` (781) بصمت)؛ `829-846` (`SwitchPowerPlan`/`UnparkAllCores`: `using (Process.Start(...)) { }` بلا `WaitForExit` ولا فحص `ExitCode` — ونافذة console قد تظهر لأن `UseShellExecute` غير مضبوط)؛ `ExecuteToolCommand` (637-661) يعيد `true` دائماً لهذه الأوامر حتى لو فشل powercfg → RL يتعلم "نجاحاً" كاذباً (نفس صنف مشكلة PolicyGate التي أُصلحت في `SmartAgent.cs:4041-4047`).
- **Minimal fix:** استبدال RealTime بـ High، والتحقق من `p.ExitCode` وإرجاع `false` عند الفشل، وضبط `CreateNoWindow=true, UseShellExecute=false`.

### F23 — P2 — تقارير الـ crash: تراكب أسماء + بلا retention +吞 استثناءات الـ dispatcher

- **Location:** `Program.cs:231-232`: `crash_{0:yyyyMMdd_HHmmss}.log` مع `StreamWriter(path, false)` — crashان في نفس الثانية يدهس أحدهما الآخر؛ `Program.cs:105` ينشئ دليل الـ crashes ولا يوجد أي تنظيف/rotation (ملفات تتراكم عبر الشهور)؛ `Program.cs:215-219`: `OnDispatcherException` يحفظ التقرير ثم `e.Handled = true` — التطبيق يستمر بعد أي استثناء على خيط UI (قد تكون الحالة بعد-فشل غير متسق) دون أي إخطار للمستخدم.
- **Minimal fix:** إضافة `DateTime.Now.Ticks` أو GUID للاسم، وسياسة retention (أحدث 20 ملف)، و`MessageBox`/toast تحذيري عند تكرار أخطاء dispatcher (مثل عتاد مرة كل دقيقة).

### F24 — P2 — تسريب في catch العام لـ RequestAdminElevationAsync

- **Location:** `AdminSessionManager.cs:224-233`: الـ `catch (Exception ex)` يضبط الحالة فقط؛ بينما المساران الخاصان (timeout 173-178، فشل handshake 189-195) يصرفان الـ client ويقتلان الـ proc. أي استثناء بعد `Connect` نجح وقبل الدخول للـ lock (مثلاً في `reader.ReadLine()` 187 إذا انقطع الـ pipe) يترك `NamedPipeClientStream` و`Process` معلقين (الـ Process قد يستمر حياً بلا والد).
- **Minimal fix:** توحيد التنظيف في `finally` يعتمد على المتغيرات المحلية (`client`/`proc`) كما في `TerminateAdminSession` (237-280).

---

## 4) نقاط قوة تم التحقق منها (لا تحتاج行动)

- **Reentrancy of Tick مزدوجة ومتقنة:** `Interlocked.Exchange(ref _tickRunning, 1)` في `SmartAgent.cs:1436/1680` + `_agentTickBusy` CompareExchange في `MainWindow.Logic.cs:764-778` — لا tick متداخل ممكن.
- **أنماط WMI الخلفية صحيحة:** battery/disk/network تستخدم `CompareExchange` + `Task.Run` + قفل `_wmiLock` قصير (`SmartAgent.cs:1972-1998, 2022-2045, 2058-2085`).
- **المجموعات الكبرى bounded:** `_decisionHistory` (1000، سطر 4367)، `_experiences` (500، سطر 5626)، `_journal` (100، سطر 4355)، `_logs` (500، سطر 5967)، `_profiles` (200، سطر 6861)، `_optimizationLog` (200، 5985)، `_undoStack` (20، 6046)، `_newHogAlerts` (20، 6017)، `_rl2Replay` (800، RL2:314)، `_toolExecutions` (MAX، ToolTraining:547)، `_terminalLogs`/`_monitorAlertStack` (60/20، `MainWindow.AI.cs:1501, 1512, 1587`)، `_knownProcesses` يُستبدل كلياً كل دورة (6024)، و`CWLog` dup-tracking محدود بـ 512 مع eviction (`CWLog.cs:34-51`).
- **MessageBus محصن ضد subscriber فاشل:** `MessageBus.cs:86-95` — استثناء subscriber لا يكسر `Publish` (مهم لأن `Events.Publish` يُستدعى من داخل الـ tick في `SmartAgent.cs:1466, 4422`).
- **ClearWinAuditLogger سليم:** rotation عند 5MB (57-81)، قفلان بترتيب ثابت `_recentMemoryLogs` ثم `_fileLock` (119-136)، sanitization للـ tokens (173-187).
- **AdminHelper له parent watchdog:** `AdminHelperProgram.cs:100-139` — الـ helper المرتفع ينهي نفسه عند موت الوالد (يغطي جزءاً من F9).
- **ترتيب الأقفال المتشعبة الملاحظ متسق** (لا deadlock مثبت): `_processCacheRefreshLock → _processCacheLock` (1696→1704)، `_fileLock → _sync` في AiPersistentMemory (213→219)، `_pipeLock → _sync` في AdminSessionManager (324→329)، `_decisionLock → _listLock` (via AddLogOpt/RecordExperience). **لكن الترتيب غير موثق** — يوصى بتوثيقه في `MEMORY.md` أو تعليق معماري لتجنب inversions مستقبلية.
- **WebUiHost/LocalWebBridge:** events تُفك في `Dispose` (`WebUiHost.cs:717-720`)، و`ProcessFailed` معالج (299-357)، والـ listener الخلفي ينظف في `Stop()` (`LocalWebBridge.cs:54-68`).

---

## 5) توصيات الأولوية التنفيذية

1. **فوراً (P0):** F2 (نقل مسارات UI الحاجبة إلى الخلفية — إصلاح نصي منخفض الخطورة عالي الأثر) ثم F1 (مدير timer-resolution مركزي).
2. **هذا الأسبوع (P1):** F5 (عزل استثناءات الـ tick)، F6 (ترتيب الإغلاق)، F3/F4 (تقليص مدة حبس `_stateLock`/`_decisionLock`)، F8 (توحيد تنفيذات الذاكرة)، F7 (سقوف RL2)، F9 (جلسة الـ helper).
3. **ضمني (P2):** F10-F24 حسب الأولوية والفرصة، مع F14/F16/F20 كجزء من عمل F1/F4.

*انتهى التقرير — كل رقم سطر مذكور في هذا التقرير تم التحقق منه بالقراءة المباشرة للملفات في تاريخ التدقيق أعلاه.*