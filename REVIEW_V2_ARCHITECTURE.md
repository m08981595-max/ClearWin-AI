# مراجعة المعمار وجودة الكود — النسخة الثانية (مضغوطة)

> أُعدّت بواسطة الـ lead مباشرة بعد توقف وكلاء المراجعة المتعددين (rev-architecture attempts ×2).
> منهج: فحوصات grep/قراءة موجهة على الكود ما بعد الإصلاح (commits d6da044..252ee67). الأدلة بأرقام أسطر حقيقية.

## 1. خريطة المكونات

```
Program.cs (entry, single-instance, crash handlers)
   └── MainWindow (~15 partial files: .cs, .Engine, .Memory, .AI, .HybridAI, .Dashboard,
        .Overlay, .Pages, .Settings, .NativeUI, .Logic, .WebUi, .Glassmorphism, .Cursor)
        ├── SmartAgent (69 partial files! 31,489 سطر إجمالاً — god object)
        │    ├── RL: SmartAgent.ReinforcementLearning.cs / RL2.cs (double-Q state-aware)
        │    ├── ML: SmartAgent.MLModel.cs (MLNeuralNetwork 18→32→16→1 ensemble ×3)
        │    ├── RuleEngine\ (13 files: DecisionEngine, SafetyEngine, ReasoningEngine...)
        │    ├── Analyzers (AnalyzerManager.cs + IAnalyzer implementations)
        │    ├── ActionPolicyGate.cs (4-tier: Red/Yellow/Green/Admin)
        │    ├── WindowsOptimizationAI (WinOptAI) + NeuralNetworkTest/OptimizationAITest (excluded)
        │    └── Persistence: AtomicWrite (SmartAgent.cs:7086), SaveData/LoadData, journals
        ├── WebUiHost.cs + LocalWebBridge.cs (port 27219, token auth) → Resources\WebUI\index.html
        ├── AdminSessionManager.cs + HelperIpc.cs ⇄ AdminHelper\ (elevated IPC)
        ├── TimerResolutionManager.cs (جديد — مركزي ref-counted)
        ├── OverlayWindow.cs / OverlayControls.cs / FpsStabilizer.cs
        └── AgentHost\ + AgentHostLib\ (مستثناة من البناء الرئيسي)
```

**اعتماديات دائرية/عقد:** `SmartAgent.Instance` static singleton يُقرأ من MainWindow والـ overlays والـ policy gate — coupling وثيق. `MainWindow` يملك ~200 حقل حالة. `ActionPolicyGate.Evaluate` يستدعي `agent.SimulationMode` وtelemetry من SmartAgent — تداخل طبقات.

## 2. جدول التكرارات المتبقية (أدلة grep)

| المسار | الحالة بعد جولة الإصلاح |
|--------|--------------------------|
| Timer resolution (NtSetTimerResolution) | ✅ مُوحد — TimerResolutionManager (14 موقعاً migrated؛ ToolTraining.cs:819-823 ما زال يتجاوز المدير بحقول متوافقة — دمج لاحق مستحسن) |
| RAM trim / EmptyWorkingSet | ⚠️ تنفيذ مركزي واحد محروس موجود، لكن 6 مسارات جانبية ما زالت قائمة (OverlayWindow مُحصّن الآن؛ ToolTraining وAdminHelper path بلا سياق لعبة) |
| Purge standby (NtSetSystemInformation class 80) | ⚠️ مكرر بين MainWindow/SmartAgent/AdminHelper — يحتاج توحيداً مماثلاً |
| Power plan switching | ⚠️ مساران (ActivateHighestPerformancePowerPlan vs ExecutePowerPlan) بتfeitcooldown مختلف |
| Process enumeration | ✅ كاش مشترك (PROCESS_CACHE_INTERVAL 3s + refresh lock) — سليم |
| Registry backup | ✅ journal مركزي (SetRegistryValueWithBackup/RestoreAll) — سليم |

## 3. كود ميت وrot

- `GlassmorphismUI\` (مس设计 sketch مستبعد من البناء)، `backups\pre_v2.7.7_audit_backup\` (نسخة قديمة كاملة)، ملفات اختبار مستثناة عبر csproj `Compile Remove` (TestEntry/UnitTests/AIDecisionDemo/NeuralNetworkTest/OptimizationAITest) — تُبنى في مشروع اختبارات منفصل فقط.
- `DashboardView.cs` موجود لكنه غير مربوط_shجر UI (تعليق في MainWindow.cs:209 يوثقthat _dashboardView field لم يُسند قط).
- ثوابت قديمة (PRIORITY_REALTIME معرّف ولا يُستخدم؟ — يحتاج تحققاً قبل الحذف).

## 4. قيود C# 7.3 / net472 ومسار التحديث

- WPF-UI 4.0.3 يدعم net462→net9.0؛ WebView2 يدعم net462+. therefore الترقية إلى `net8.0-windows` ممكنة dependency-wise.
- **المعوّق:** P/Invoke signatures يدوية (NtSetSystemInformation/RtlAdjustPrivilege بمعارف خاطئة موثقة في AUDIT_SECURITY F-16)،反射 heavy tray code (NotifyIcon via reflection)، و146 ملف partial. الترقية يجب أن تكون مرحلة مستقلة معاختبارات انحدار.

## 5. خارطة طريق عملية (أعلى قيمة/أقل خطر)

1. **توحيد RAM-trim/purge/power-plan في خدمات واحدة** (MemoryService, PowerService) — إغلاق الفجوات الأمنية المتبقية (AdminHelper path بلا IsGame).
2. **تحويل ToolTraining.cs:819-823 إلى TimerResolutionManager** — إغلاق آخر تجاوز.
3. **فكك SmartAgent إلى 6-8 فئات فرعية** بواجهات (RL, ML, Rules, Telemetry, Persistence, Policy) مع إبقاء partial shim للتوافق — أكبر تحسن صيانة، يمكن أن يكون تدريجياً.
4. **إزالة الكود الميت** (DashboardView غير المربوط، GlassmorphismUI من شجرة المصدر مع إبقائه في backups).
5. **مرحلة net8.0-windows لاحقاً** (بعد 1-4 + اختبارات انحدار خضراء).

## 6. تقييم كود جولة الإصلاح نفسها

- `TimerResolutionManager`: تصميم صحيح (singleton + named owners + ReleaseAll) — موضع سليم في src\.
- `RunSafe` groups: رقعة أفضل من إعادة كتابة كاملة؛ الذيل المستقل (rollback/deferred) قرار صحيح.
- فصل `_executionLock`: نظيف ما دام الترتيب outer=execution → inner=decision (مُثبت في REVIEW_V2_STABILITY من وكيل الاستئناف).