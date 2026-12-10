# تقرير تدقيق الأمان — ClearWin 2.7.7 (Security Vulnerability Audit)

**النطاق:** `src\` (بما فيها `src\AdminHelper\`)، و`Resources\WebUI\index.html`، وسكربتات التثبيت ذات الصلة.
**التاريخ:** 2026-12-10 — **الأسلوب:** قراءة static analysis مباشرة على الكود المصدري (grep/read)؛ كل نتيجة موثقة بمسار ملف وأرقام أسطر تم التحقق منها فعلياً. لم يتم تعديل أي ملف مصدري.
**ملاحظة:** لم يُشغَّل graphify حسب تعليمات المهمة.

---

## 1. الملخص التنفيذي (Executive Summary)

| # | Severity | FINDING | الموقع الرئيسي |
|---|----------|---------|----------------|
| F-01 | **P0** | Local Privilege Escalation / UAC Bypass عبر المساعد الإداري المرتفع: token مقروء لكل عمليات المستخدم + pipe باسم ثابت + تعطيل فحص PID (`--parent 0`) + سكربتات tweaks في مجلد قابل للكتابة (per-user install) | `register-helper-task.ps1`، `src\AdminHelper\AdminHelperProgram.cs`، `src\HelperIpc.cs` |
| F-02 | **P1** | LocalWebBridge token يُوزَّع بدون مصادقة داخل HTML (GET /) — أي عملية محلية تجمع الـ token وتستهلك `/api/action` (UAC spam، DoS، تسريب معلومات)؛ بدون rotation أو rate limiting | `src\LocalWebBridge.cs:364-380, 253-260` |
| F-03 | **P1** | DOM XSS في `renderAiDecisionFeed`: حقول سجل التدريب (rationale من مخرجات موديل الذكاء الاصطناعي) تُحقن في `innerHTML` بدون تهريب — جسر postMessage يمنح صلاحيات إجراءات النظام | `Resources\WebUI\index.html:4353-4376, 4479-4506` |
| F-04 | **P1** | تجاوز تأكيد المستخدم (Yellow Tier): علم `confirmed` يأتي من payload صفحة الويب نفسها → قتل عمليات صامت وعبث بمفاتيح Run | `src\MainWindow.WebUi.cs:477-493, 526-546` + `src\ActionPolicyGate.cs` |
| F-05 | **P1** | `RunCustomScript` محمية blacklist قابلة للتحايل (`-EncodedCommand`, `irm`, `Remove-Item`, `taskkill`, `net localgroup`...) وأوامر الأدوات محفوظة في `tools.dat` قابل للكتابة | `src\SmartAgent.ToolTraining.cs:932-1005, 1412-1481` |
| F-06 | **P1** | Web Installer: فشل توافق SHA-256 لا يمنع التثبيت + `/url=` يقبل أي مصدر (بدون إلزام HTTPS أو pinned host) + تثبيت صامت بصلاحيات مدير | `src\WebInstaller\WebInstallerProgram.cs:344-348, 466-495, 519-537` |
| F-07 | P2 | `escapeJs` لا يهرّب علامات الاقتباس المزدوجة → attribute injection في جدول بدء التشغيل (أسماء من السجل/Registry) | `index.html:3503, 3541, 3838-3841` |
| F-08 | P2 | WebView2 غير مقسّى: إعدادات افتراضية (DevTools مفعّل)، لا يوجد `NavigationStarting`/تحديد origins مسموحة للتنقل | `src\WebUiHost.cs:195-232` |
| F-09 | P2 | توكن المساعد الإداري يُمرَّر في سطر الأوامر (command line) — مرئي عبر WMI/ETW وملف تعريف الـ Scheduled Task | `src\AdminSessionManager.cs:128-135`، `register-helper-task.ps1:22` |
| F-10 | P2 | Pipe squatting: اسم الأنبوب الثابت `ClearWinAgentHost` يمكن لعملية محلية الاستيلاء عليه (DoS + انتحال استجابات الـ elevated kills) | `src\HelperIpc.cs:18`، `src\AdminHelper\AdminHelperProgram.cs:183-231` |
| F-11 | P2 | تجاوز طوارئ الـ Red Tier في `ActionPolicyGate` يعتمد `Contains` على نص الـ actionId + حرارة من حالة الوكيل نفسه | `src\ActionPolicyGate.cs:126-184` |
| F-12 | P2 | `ProcessWhitelist.json` (DevWhitelist) قابل للكتابة بدون أي سلامة → إفلات عمليات المهاجم من القتل/التخزين التلقائي | `src\DevWhitelist.cs:30-54`، `src\SmartAgent.HybridAI.cs:1057-1061` |
| F-13 | P2 | `startup.toggle` ينفذ `DeleteValue/SetValue` على مفاتيح Run باسم قادم من payload الويب بدون مقابل بقائمة الفحص | `src\MainWindow.WebUi.cs:503-518`، `src\SmartAgent.StartupClassifier.cs:140-186` |
| F-14 | P2 | `SmartAgent.TryRunUndoScript` يبنى منه مسار سكربت PowerShell بدون فحوص path traversal/reparse الموجود في `ResolveTweakScriptPath` (latent) | `src\SmartAgent.cs:6408-6430` |
| F-15 | P3 | مقارنة token بـ `string.Equals` (غير constant-time)، `/api/metrics` بدون أي مصادقة، واستخراج `action` من JSON يدوي وهش | `src\LocalWebBridge.cs:255, 230-242, 287-301` |
| F-16 | P3 | P/Invoke غير آمن/غير دقيق في AdminHelper (`NtSetSystemInformation` ببافر int خام، ثوابت `RtlAdjustPrivilege` وتعليقات مضللة) | `src\AdminHelper\AdminHelperProgram.cs:15-22, 469-503` |
| F-17 | P3 | لا يوجد Content-Security-Policy في لوحة التحكم؛ والـ bridge يحقن سكربت inline (يتعارضان مع أي CSP لاحق) | `index.html` (غير موجود)، `src\LocalWebBridge.cs:373-378` |

**عدد النتائج:** P0 = 1، P1 = 5، P2 = 8، P3 = 3.

---

## 2. التفاصيل لكل نتيجة

### F-01 — P0: تصعيد صلاحيات محلي (UAC Bypass) عبر قناة AdminHelper الإدارية

**الموقع:**

- `register-helper-task.ps1:6` — اسم الأنبوب ثابت: `$pipeName = 'ClearWinAgentHost'`.
- `register-helper-task.ps1:17-19` — التوكن يكتب في `%LOCALAPPDATA%\ClearWin\agenthost_helper.token` بـ `Set-Content` افتراضي (وراثة ACL لمجلد LOCALAPPDATA — أي عملية تعمل بهوية نفس المستخدم تقرأه؛ لا يوجد أي ACL مقيد).
- `register-helper-task.ps1:22-23` — الـ Scheduled Task يسجل بـ `RunLevel Highest` ويبدأ عند Logon، والوسيط يتضمن `--parent 0`.
- `installer.iss:73, 90` — المثبت يشغّل السكربت فعلياً أثناء التثبيت.
- `src\AdminHelper\AdminHelperProgram.cs:201-219` — فحص PID (`GetNamedPipeClientProcessId`) يُنفَّذ فقط إذا كان `expectedParentPid > 0`؛ مع `--parent 0` **يُلغى التحقق من هوية العميل كلياً**.
- `src\AdminHelper\AdminHelperProgram.cs:167-181` — `PipeSecurity` تمنح `ReadWrite` لـ SID المستخدم الحالي — أي أن أي عملية بهوية نفس المستخدم (حتى medium integrity مثل عملية تابعة للمتصفح) تستطيع فتح الأنبوب.
- `src\AdminHelper\AdminHelperProgram.cs:302-332` — بعد handshake بالتوكن تُنفَّذ: `process.kill` (قتل أي PID غير مدرج في blocklist بصلاحيات elevated)، `tweak.apply/undo` (تشغيل PowerShell)، `session.shutdown`، `system.flush_dns`، `system.purge_standby`، `system.create_restore_point`.
- `src\HelperIpc.cs:18, 77-120, 140-145` — العميل نفسه يقرأ نفس ملف التوكن ويستخدم الاسم الثابت.
- `src\SmartAgent.HybridAI.cs:1084-1099` — المحرك يسلّم عمليات الـ elevated kill تلقائياً عبر هذه القناة.
- `Install-ClearWin-PerUser.ps1:18, 73-76` — في التثبيت per-user يكون `Resources\tweaks` (مصدر سكربتات `tweak.apply` المرتفعة في `AdminHelperProgram.cs:605-670`) داخل `%LOCALAPPDATA%` أي **قابل للكتابة من نفس المستخدم**.

**الجذر السبب (Root Cause):** الاعتماد على "سر مشترك" (token) يُخزَّن ويُمرر في مكانين قابلين للقراءة محلياً (ملف LOCALAPPDATA + سطر أوامر الـ task)، مع تعطيل فحص PID في المسار المدعوم من الـ scheduled task، واسم أنبوب ثابت وقابل للاستيلاء، وACL أنبوب تسمح لكل عمليات المستخدم.

**الأثر (Impact):** أي برنامج خبيث/عملية محلية بهوية المستخدم (مثلاً نزّلها المتصفح) يمكنها: قتل أي عملية غير محمية بصلاحيات مسؤول، تنفيذ تعديل نظام عبر PowerShell مرتفع، وتعطيل المساعد (`session.shutdown`) — أي **تجاوز UAC كامل**. وفي تثبيت per-user يمكن أيضاً كتابة `apply.ps1` خبيثاً لينفذ عند أول `tweak.apply` شرعي = تنفيذ كود برمجيات مسؤول.

**الإصلاح الأدنى المقترح:**

1. في `register-helper-task.ps1` تمرير `--parent` حقيقي أو استبداله بتحقق من توقيع/مسار العملية المتصلة، وعدم كتابة التوكن في ملف عام بل تمريره عبر environment block أو قناة موروثة.
2. تقييد ACL ملف التوكن و`Resources\tweaks` (منع الكتابة لغير المسؤول) أو التحقق من بصمة السكربتات (hash manifest) قبل التنفيذ المرتفع في `AdminHelperProgram.ExecuteTweak`.
3. جعل اسم الأنبوب عشوائياً لكل جلسة (كما يفعل `AdminSessionManager.cs:112`) بدلاً من ثابت معروف.

---

### F-02 — P1: توكن LocalWebBridge يُوزَّع بدون مصادقة على نفس القناة المفتوحة

**الموقع:**

- `src\LocalWebBridge.cs:364-380` — خدمة الملفات الساكنة (GET) لا تتطلب أي توكن، ولكل ملف `.html` يُحقن `window.__clearWinToken = '<token>'` داخل الصفحة المقدَّمة.
- `src\LocalWebBridge.cs:187-210` — فحوص Origin/Referer/Sec-Fetch-Site تنفَّذ فقط **عند وجود** الترويسات؛ عميل HTTP محلي (curl/PowerShell/أي malware) يرسل ترويسة `Origin: http://127.0.0.1:27219` المفبرزة أو لا يرسل شيئاً فيجتاز الفحص.
- `src\LocalWebBridge.cs:253-260` — البوابة الوحيدة لـ `POST /api/action` هي التوكن (bearer) نفسه.
- `src\LocalWebBridge.cs:32-37, 54-68` — التوكن يُولَّد مرة واحدة (RNGCryptoServiceProvider، 32 بايت — قوة كافية) ولا يتم تدويره إطلاقاً طوال عمر التطبيق.
- الإجراءات المتاحة بعد التوكن (رغم فلتر `IsSensitiveBridgeAction` في `:113-147`) تشمل على سبيل المثال: `health:restore-point` (`src\MainWindow.WebUi.cs:1492-1515` الذي يستدعي `CreateClearWinRestorePoint` → Phase C بإقلاع PowerShell عبر `Verb="runas"` في `src\MainWindow.Pages.cs:1813-1828`)، `window:close` (إغلاق التطبيق)، `audit:get-logs` و`catalog:get-all` (تسريب سجلات)، `ai-memory:clear/export`، `game:*`، `theme:*`، `scan`، `memory`.

**الجذر السبب:** نمط "سر يُسلَّم عبر قناة غير محمية" — التوكن مخصص للواجهة لكن يُقدَّم لأي مستعلم على نفس المنفذ بدون مصادقة، وفحوص المشتق (Origin) عديمة القيمة أمام عميل محلي يتحكم بترويساته.

**الأثر:** أي عملية محلية يمكنها انتحال هوية الواجهة: إغراق المستخدم بنوافذ UAC (سرقة نقرات/إزعاج)، إغلاق التطبيق، سحب سجلات التدقيق (معلومات عن أنشطة النظام ومسارات المستخدمين)، وتشغيل إجراءات تحسين غير مؤكدة.

**الإصلاح الأدنى المقترح:** عدم حقن التوكن في HTML المقدَّم (اكتفِ بتسليمه عبر قناة WebView2 في `src\WebUiHost.cs:254-259`)، وإضافة rate-limiting + قفل بعد محاولات فاشلة، وتدوير التوكن دورياً؛ الأفضل: استبدال HTTP bearer بتحقق على مستوى نظام (مثلاً أنبوب مسمّى بـ DACL Process-only).

---

### F-03 — P1: DOM XSS في تغذية قرارات الذكاء الاصطناعي (innerHTML بلا تهريب)

**الموقع:**

- `Resources\WebUI\index.html:4353-4376` — `renderAiDecisionFeed` يبني `tbody.innerHTML` بحقول `r.step`, `r.timestamp`, `r.chosen`, `r.optimal`, `r.reward`, `r.metrics`, `r.rationale` **بدون** `escapeHtml` (التنظيف الوحيد حذف الـ backticks في `:4360-4365`).
- `index.html:4479-4506` — هذه الحقول تُحلّ من جدول markdown ملف `clearwin_ai_training_log.md` عبر `fetch` نسبي (يخدمه الـ bridge من `Resources\WebUI\` — الملف موجود فعلياً في المجلد، ويُقرأ من المحرك/الـ trainer).
- `clearwin_ai_trainer.py:905` — حقل `rationale` هو `reasoning` من مخرجات موديل الذكاء الاصطناعي (محتوى غير موثوق المصدر)، والـ trainer يكتب السجل بـ `subprocess.run(..., shell=True)` في مواضع أخرى (`:64, :866`).
- للمقارنة: `renderAiDecisionCard` (`index.html:3714-3723`) وبق جداول startup/audit/catalog تستخدم `escapeHtml` — الفجوة محصورة في هذا المسار.
- سياق الاستغلال: أي XSS هنا يعمل داخل WebView2 الذي يملك `window.chrome.webview.postMessage` (`index.html:2327-2351`) → يمكن إرسال أي action مسموح في `src\WebUiHost.cs:43-82` بما فيها `apps.kill-process` (مع `confirmed:true` انظر F-04)، `clean:all` (حذف ملفات `src\MainWindow.Pages.cs:536-597`)، `admin:request-elevation` (نوافذ UAC)، `autonomy:toggle-green`.

**الجذر السبب:** اعتبار بيانات سجل التدريب "موثوقة" وعرضها كـ HTML خام، مع أن مصدرها مخرجات موديل/ملف قابل للتعديل محلياً.

**الأثر:** تنفيذ كود ويب داخل سياق لوحة التحكم → استدعاء إجراءات نظام عبر الجسر (قتل عمليات، تنظيف ملفات، إغراق UAC، تغيير حالة الاستقلالية).

**الإصلاح الأدنى المقترح:** تمرير كل الحقول عبر `escapeHtml` في `:4367-4375`، وإضافة `<meta http-equiv="Content-Security-Policy" content="default-src 'self'; script-src 'self'">` (مع ملاحظة تعارض F-17 مع حقن التوكن inline).

---

### F-04 — P1: تأكيد المستخدم يُدّعى من العميل (payload `confirmed:true`) لتجاوز بوابة Yellow Tier

**الموقع:**

- `src\MainWindow.WebUi.cs:526-546` — `apps.kill-process`: `bool isConfirmed = WebUiHost.ExtractJsonBool(payload, "confirmed")` — قيمة تأتي من رسالة صفحة الويب نفسها؛ نافذة `MessageBox` تظهر فقط عندما ترجع البوابة `RequiresUserConfirmation_YellowTier` أي عندما `confirmed=false`.
- `src\MainWindow.WebUi.cs:477-493` — نفس النمط في `startup.toggle`.
- `src\ActionPolicyGate.cs:188-196, 223-231` — البوابة تثق بالمعامل `userExplicitlyConfirmed` الممرر لها من المستدعي.
- `src\WebUiHost.cs:73-82` — البادئات `apps.` و`startup.` مسموحة أصلاً في allowlist رسائل WebView2.

**الجذر السبب:** خلط في حدود الثقة: "إثبات التأكيد" يجب أن يصدر من حدث UI أصلي (نقرة المستخدم على dialog من التطبيق) وليس من حقل JSON ترسله الصفحة.

**الأثر:** مع أي XSS (F-03/F-07) أو أي سكربت مخترق للوحة: قتل صامت لأي عملية غير محمية (حذف بيانات غير محفوظة، إسقاط تطبيقات أمان غير محظورة بالاسم)، وتعطيل/تفعيل عناصر بدء تشغيل — دون أي تفاعل من المستخدم.

**الإصلاح الأدنى المقترح:** اعتبار `confirmed` في payload غير صالح إلا إذا صدر عن مسار تأكيد native (مثلاً token عشوائي يولده التطبيق عند إظهار الـ MessageBox ويُعاد مع طلب التأكيد)، أو فرض MessageBox دائماً على إجراءات Yellow من قناة الويب.

---

### F-05 — P1: `RunCustomScript` — blacklist قابلة للالتفاف + مصدر الأوامر ملف قابل للكتابة

**الموقع:**

- `src\SmartAgent.ToolTraining.cs:932-1005` — التحصين: بادئة `cmd:`/`powershell:` فقط (`:943-948`)، وحروف خطرة `& | ; ` $ > <` (`:950-956`)، وقائمة `blockedWords` (`:958-972`).
- ثغرات الالتفاف الموثقة في الكود نفسه: `blockedWords` تشمل `"powershell -enc"` لكن البادئة تُقتطع أصلاً قبل الفحص (`:940`) فلا يمكن أن تظهر كلمة powershell داخل `actualCmd` — أي أن `-EncodedCommand` غير محجوب إطلاقاً؛ وكذلك `Invoke-RestMethod`/`irm`/`Invoke-WebRequest`/`iwr` غير محجوبة (المحجوب `downloadstring/curl/wget` فقط)، و`Remove-Item`/`Stop-Process`/`taskkill`/`reg add`/`net localgroup ... /add` غير محجوبة (المحجوب `net user` فقط)، والأقواس والعلامات المسموحة تسمح ببناء arguments كاملة. أمثلة تنجح: `powershell: Remove-Item -Path 'C:\Users\x\Documents\*' -Recurse` أو `cmd: taskkill /f /im MsMpEng.exe` (ملاحظة: `taskkill` ليس في القائمة).
- `src\SmartAgent.ToolTraining.cs:1412-1481` — مكتبة الأدوات تُحفظ/تُقرأ من `tools.dat` تحت `_toolDataDir` (`:94` — داخل مجلد بيانات المستخدم) بتنسيق نصي بدون أي توقيع/هاش، والحقل `tool.Command` يُقرأ كما هو (`:1460`) ثم يُنفَّذ في `:704-706`.

**الجذر السبب:** اعتماد blacklist بدلاً من allowlist لأوامر shell، مع تخزين أوامر قابلة للتنفيذ في ملف بيانات غير محمي السلامة.

**الأثر:** أي عملية محلية تكتب `tools.dat` يمكنها زرع أداة بأمر `powershell:`/`cmd:` يُنفَّذ بهوية المستخدم عندما يختاره الوكيل الذكي؛ وحتى بدون الكتابة، الالتفافات أعلاه تكسر حاجز SEC-06 المزعوم.

**الإصلاح الأدنى المقترح:** حذف مسار `cmd:`/`powershell:` العام والاعتماد على معرّفات أدوات صريحة (switch على `tool.Id`)؛ إن أُبقيFile فليكن `tools.dat` موقعاً محمياً بتوقيع HMAC/هاش منظم، وتوسيع الفحص إلى allowlist للكلمات المفتاحية بدل blacklist.

---

### F-06 — P1: Web Installer — فحص السلامة غير حاسم (fail-open) + عنوان تنزيل قابل للحاجة

**الموقع:**

- `src\WebInstaller\WebInstallerProgram.cs:344-348` — عند عدم تطابق SHA-256 مع `ExpectedSha256` (`:66`) يظهر تحذير فقط ثم **"جاري المتابعة بحذر"** — أي أن التحقق الشكلي لا يمنع شيئاً.
- `:466-495` — `AcquirePackageAsync` يقبل `/url=` من وسائط سطر الأوامر (`:470-476`) بدون أي تحقق منScheme أو المضيف، ثم `WebClient.DownloadFileTaskAsync` (`:494`).
- `:519-537` — `ExecuteInstallerAsync` يشغل الملف النازل بـ `/VERYSILENT /SUPPRESSMSGBOXES` مع `UseShellExecute=true`؛ و`:26-37` يرفع الصلاحيات ذاتياً عبر `Verb="runas"`.

**الجذر السبب:** اعتبار مصدر التنزيل من GitHub/release "آمناً" افتراضياً، وجعل فحص الهاش تشويقياً بدل شرط أمان، وترك مصدر التنزيل قابلاً للتحكم من وسائط سطر الأوامر.

**الأثر:** (1) إذا حدث compromise في مستودع الإصدار أو DNS/CDN → تثبيت خبيث بصلاحيات مدير بلا أي حاجز فعلي. (2) أي هندسة اجتماعية تجعل الضحية تشغل المثبت بوسيط `/url=http://attacker/payload.exe` → تنفيذ كود مسؤول صامت. (3) حتى مسار `InstallWebView2EvergreenAsync` (`:405-436`) يشغل bootstrapper من `go.microsoft.com` fwlink بدون هاش.

**الإصلاح الأدنى المقترح:** جعل فشل `VerifySha256` `return`/`throw` صارماً (fail-closed)، وقصر `/url` على `https://github.com/...` pinned (مقارنة المضيف والمسار)، والتحقق من التوقيع الرقمي (Authenticode) للحزمة قبل التنفيذ.

---

### F-07 — P2: `escapeJs` لا يهرّب `"` → attribute injection في جدولي startup/apps

**الموقع:**

- `Resources\WebUI\index.html:3838-3841` — `escapeJs` يهرّب `\` و`'` فقط.
- `index.html:3503` — `onclick="toggleStartup('${escapeJs(it.name)}','${escapeJs(it.hive)}')"` داخل سمة مقنطة بـ `"` — قيمة `it.name` تأتي من مفاتيح Registry Run (`src\SmartAgent.StartupClassifier.cs:106-112`)؛ أسماء قيم Run تحتوي `"` قانونية ونادر ما تُستخدم، ومع HKCU يمكن لأي malware إنشاء such entry.
- `index.html:3541` — نفس النمط `killProcess(${p.pid},'${escapeJs(p.name)}')` (أسماء العمليات المقيدة عملياً — الخطر أقل).
- كذلك `escapeHtml` (`:3834-3837`) لا يهرّب `'` — أي استخدام لاحق داخل سمة مفردة سينكسر.

**الأثر:** كسر حدود السمة → حقن event handler → XSS بنفس سلسلة الاستغلال في F-03/F-04.

**الإصلاح الأدنى:** توسيع `escapeJs` ليشمل `"` و`<` و`>` (أو الأفضل: استبدال onclick inline بـ `addEventListener` + `dataset`)، وإضافة `'` إلى `escapeHtml`.

---

### F-08 — P2: WebView2 بلا تقوية (إعدادات افتراضية + لا قيود تنقل)

**الموقع:**

- `src\WebUiHost.cs:195-232` — `CoreWebView2Environment.CreateAsync(null, userDataDir)` ثم `EnsureCoreWebView2Async(env)` **بدون** `CoreWebView2EnvironmentOptions`/`CoreWebView2Settings` مخصصة. البحث في كل `src\*.cs` لا يجد أي استخدام لـ `CoreWebView2Settings`/`SetVirtualHostNameToFolderMapping`/`AreDevToolsEnabled` → DevTools يبقى مفعّلاً افتراضياً (F12)، وسياق القائمة الافتراضي متاح.
- لا يوجد معالج `NavigationStarting`/`NewWindowRequested` — التنقل غير محصور على `file://` تحت `Resources\WebUI` أو `appassets.html`؛ الحماية الوحيدة في مرحلة لاحقة عبر `IsTrustedWebUiUri` (`:471-503`) التي تتجاهل رسائل خارج النطاق النظيف لكن لا تمنع التنقل في حد ذاته (تصعيد سطح الهجوم إذا وصل أي link/xss إلى `location.href`).

**الإصلاح الأدنى:** ضبط `settings.AreDevToolsEnabled=false`, `AreDefaultContextMenusEnabled=false`, `IsWebMessageEnabled` حسب الحاجة، وإضافة `NavigationStarting` يرفض أي URI ليس `file://` داخل webRoot أو `https://appassets.html`.

---

### F-09 — P2: توكن المساعد الإداري على سطر الأوامر

**الموقع:**

- `src\AdminSessionManager.cs:128-135` — `Arguments = "--pipe {0} --token {1} --parent {2}"` — توكن 64 حرفاً (`GenerateSecureToken` `:911-924` — عشوائي جيد) لكن ظاهر في command line العملية المرتفعة.
- `register-helper-task.ps1:22` — نفس التوكن مخزّن في `Arguments` لتعريف الـ Scheduled Task (يظهر في XML المهمة و events).

**الأثر:** أسرار سطر الأوامر قابلة للقراءة عبر WMI (`Win32_Process.CommandLine`) وETW وأدوات list processes — قناة تسريب إضافية لتوكن F-01.

**الإصلاح الأدنى:** تمرير التوكن عبر stdin للعملية أو ملف مؤقت بـ ACL صارح يُحذف بعد handshake، أو الاعتماد على DACL الأنبوب (SID المستخدم) بدون سر مشترك أصلاً.

---

### F-10 — P2: Pipe squatting على الاسم الثابت `ClearWinAgentHost`

**الموقع:**

- `src\HelperIpc.cs:18, 88-91` — العميل يتصل باسم ثابت معروف مسبقاً.
- `src\AdminHelper\AdminHelperProgram.cs:183-198` — الخادم ينشئ أنبوباً واحداً (`maxInstances=1`) بنفس الاسم؛ إذا استولت عملية محلية (نفس SID — مسموح بـ `PipeSecurity` في `:167-181`) بالأنبوب أولاً، فإن الخادم المرتفع يفشل في الإنشاء (أو يستقبل العميل الخبيث طلبات الـ kill ويقرأها وينتحل `{"success":true}`).

**الأثر:** تعطيل مسار الـ elevated kill (DoS) أو تضليل المحرك بنتائج كاذبة + كشف أسماء/معرفات العمليات المستهدفة.

**الإصلاح الأدنى:** اسم أنبوب عشوائي لكل إقلاع/جلسة يُمرر بقناة محمية، أو تحقق متبادل (توقيع العميل/PID) كما في F-01.

---

### F-11 — P2: تجاوز Red Tier الطارئ بـ substring match

**الموقع:**

- `src\ActionPolicyGate.cs:126-184` — إجراء Red ذاتي (AI/Autopilot) يُسمح إذا `CpuTemp >= 95.0` و`actionId.Contains("emergency"|"thermal"|"cool"|"throttle")`. المعرّف يأتي من مقترحات الوكيل/القواعد، والحرارة من حالة الوكيل نفسها (وقد تكون simulation mode — انظر `sandbox:toggle` في `src\MainWindow.WebUi.cs:1517-1527`).

**الأثر:** أي إجراء Red مسجل يحتوي إحدى هذه الكلمات في معرّفه يمكن أن يمر ذاتياً عند قراءة حرارة مرتفعة (حتى لو كانت مفبركة/محاكاة). عملياً الكتالوج الحالي يحد الأثر (`hardware.emergency_cool` ومسارات alias)، لكنه تصميم هش.

**الإصلاح الأدنى:** allowlist صريح بمعرّف الإجراء الطارئ (`hardware.emergency_cool` فقط) بدل `Contains`، مع تحقق مستقل من الحرارة (قراءة حساس مباشرة) وعدم قبول SimulationMode كمصدر.

---

### F-12 — P2: DevWhitelist ملف قابل للكتابة يتحكم في سياسة القتل التلقائي

**الموقع:**

- `src\DevWhitelist.cs:30-54` — `ProcessWhitelist.json` في مجلد التشغيل أو `%LOCALAPPDATA%\ClearWin` — بلا ACL/توقيع؛ والتحقق من `enabled` parsing هَش (`:82-93`).
- `src\SmartAgent.HybridAI.cs:1057-1061` — `IsWhitelisted` تعفي العملية من القتل تماماً.

**الأثر:** برنامج خبيث يضيف اسم عملية (أو اسم بديل) إلى القائمة → إفلات من التنظيف/القتل التلقائي لـ ClearWin؛ والعكس (حذف أسماء من القائمة) قد يتسبب بقتل عمليات شرعية — مشكلتا سلامة وتوافر معاً.

**الإصلاح الأدنى:** نقل القائمة لموقع محمي (HKLM أو ملف بتوقيع) وتسجيل أي تعديل في `agenthost.log`، وfail-closed عند خطأ parsing.

---

### F-13 — P2: `startup.toggle` يعمل على أسماء Registry قادمة من الويب بلا تحقق

**الموقع:**

- `src\MainWindow.WebUi.cs:503-518` — `itemName`/`hive` من `payload`؛ لا مقابلتها بقائمة عناصر بدء التشغيل التي فحصها للتو (`GetStartupItemsJson`).
- `src\SmartAgent.StartupClassifier.cs:140-186` — `ExecuteStartupDisable/Restore` تنفذ `key.DeleteValue(name)`/`backup.SetValue(name, ...)`/`key.SetValue(name, backupVal)` على `...\CurrentVersion\Run` (HKLM أو HKCU حسب hive).

**الأثر:** مع XSS (F-03/F-04) يمكن حذف قيم Run عشوائية (تخريب persistence لبرامج شرعية — بما في ذلك أدوات الأمان) أو إعادة قيم من backup قديم. الأثر محصور بمفاتيح Run ولا يشمل مسارات keys أخرى لأن hive/name يقيّدان موضعياً — لكن `name` نفسها غير مقيدة.

**الإصلاح الأدنى:** مطابقة `itemName` حرفياً مع القائمة الممسوحة حديثاً (server-side cache) ورفض أي آخر.

---

### F-14 — P2: `TryRunUndoScript` بدون containment (latent path traversal)

**الموقع:**

- `src\SmartAgent.cs:6408-6430` — `scriptPath = Path.Combine(baseDir, "Resources","tweaks", tweakName, "undo.ps1")` ثم `powershell -File "<scriptPath>"` — بلا فحوص `..`/`/`/`\` ولا `StartsWith(tweaksRoot)` ولا reparse-point checks الموجودة في `src\MainWindow.Pages.cs:1556-1600` (`ResolveTweakScriptPath`) وفي `src\AdminHelper\AdminHelperProgram.cs:623-662`.
- حالياً المستدعون يمررون أسماء catalog-validated، لذا الاستغلال يتطلب تسريب اسم غير مقيد إلى `BeginTweakEvaluation` — لكن التناقض بين المسارين خطر كامن (defense-in-depth مفقود).

**الإصلاح الأدنى:** إعادة استخدام `ResolveTweakScriptPath` (أو دالة مشتركة) في `TryRunUndoScript`.

---

### F-15 — P3: نقاط تقوية في LocalWebBridge

**الموقع والسبب:**

- `src\LocalWebBridge.cs:255` — مقارنة التوكن `string.Equals(..., StringComparison.Ordinal)` ليست constant-time (خطر timing عملي محدود على localhost، لكن `CryptographicOperations.FixedTimeEquals` مجاني).
- `:230-242` — `GET /api/metrics` بدون توكن وبدون إلزام Origin — أي عملية محلية تقرأ مقاييس حية (أسماء CPU/GPU، حالة الاتصال) — تسريب معلومات منخفض.
- `:287-301` — استخراج `action` من body بـ `IndexOf("\"action\"")` بدل JSON parser — قد يلتقط مفتاحاً داخل قيمة نص أخرى؛ لا يوجد bypass لأن نفس المتغير يُفحص ويُنفذ، لكنه fragile.
- لا يوجد rate limiting على `/api/action` (تجارب توكن غير محدودة).

**الإصلاح الأدنى:** fixed-time compare، استخدام `JavaScriptSerializer`/parser موجود (مثل `AdminSessionManager.TryParseTopLevelJsonObject`)، وسّمة simple throttle (مثلاً 30 طلب/دقيقة).

---

### F-16 — P3: P/Invoke غير دقيق في AdminHelper

**الموقع:**

- `src\AdminHelper\AdminHelperProgram.cs:15-16, 469-503` — `NtSetSystemInformation(80, ptr, 4)` يمرر int خام مكان `PSYSTEM_MEMORY_LIST_INFORMATION` (يعمل مصادفة على x64 لكنه غير موثق/هش)، و`RtlAdjustPrivilege(19, ...)` بتعليق يسمي `SeProfileSingleProcessPrivilege / Quota` — الثابت 19 لا يطابق ما في التعليق؛ أي خلط مستقبلي في رقم الامتياز = سلوك غير مقصود.
- `:21-22` — `GetNamedPipeClientProcessId(SafePipeHandle, out uint)` بلا توثيق لمعالجة فشل الـ marshaling (النتية تُفحص `:205` — مقبول).

**الإصلاح الأدنى:** تعريف structs صحيحة، استخدام ثوابت امتيازات موثقة، والتحقق من `Marshal.GetLastWin32Error`.

---

### F-17 — P3: غياب CSP وتعارضه مع حقن التوكن

**الموقع:**

- `Resources\WebUI\index.html` — لا يوجد أي `<meta http-equiv="Content-Security-Policy">` (تحقق بالبحث: لا نتائج).
- `src\LocalWebBridge.cs:373-378` — يحقن `<script>window.__clearWinToken=...</script>` inline — أي CSP صارم (`script-src 'self'`) سيكسره؛ يجب تصميم الحل معاً (نقل التوكن إلى ملف `token.js` خارجي يخدمه الـ bridge، ثم تفعيل CSP).

**الإصلاح الأدنى:** خدمة التوكن كملف JS منفصل + إضافة CSP يغطي `script-src`/`style-src`/`connect-src`.

---

## 3. نقاط تم التحقق منها وسُجلت كآمنة (من أجل الشمول)

- **Path traversal في خدمة الملفات الساكنة:** `src\LocalWebBridge.cs:345-362` — `GetFullPath` + `StartsWith(webRoot + separator)` بعد تطبيع الواصل — سليم.
- ** containment سكربتات Tweaks في الـ helper:** `src\AdminHelper\AdminHelperProgram.cs:580-662` — regex للملف target + allowlist `_knownTweaks` + فحص reparse points + StartsWith — سليم كحاجز (لكن انظر F-01 بخصوص writable directory).
- **Deserialization:** لا يوجد `BinaryFormatter`/`NetDataContractSerializer`/`JavaScriptSerializer`/`LosFormatter` في `src\*.cs` (بحث شامل: لا نتائج) — كل JSON parsing يدوي fail-closed (`src\AdminSessionManager.cs:582-732` يرفض duplicate keys وtrailing characters).
- **الأسرار في الكود:** لا مفاتيح API أو passwords hardcoded في كود الإنتاج (النطاق الوحيد: test fixture في `src\UnitTests.cs:2498-2499`).
- **قوة التوكنات:** كلا التوكنين (bridge وhelper) 32 بايت من RNGCryptoServiceProvider — إنتروبي كافٍ (`src\LocalWebBridge.cs:32-37`، `src\AdminSessionManager.cs:911-924`)؛ المشكلة في التوزيع لا التوليد (F-01/F-02/F-09).
- **Allowlist الـ helper:** `src\AdminHelper\AdminHelperProgram.cs:291-333` — fail-closed على مجهول، وblocklist للعمليات الحرجة (`:375-385`) يشمل lsass/servicing/csrss/dwm/explorer/msmpeng.
- **غسل متغيرات البيئة:** `src\AdminHelper\AdminHelperProgram.cs:90-98` و`src\MainWindow.Pages.cs:1957-1965` — إزالة `CLEARWIN_TEST_*` قبل تشغيل السكربتات — ممارسة جيدة.
- **Origin checks للـ bridge أمام المتصفحات:** ترفض Origins خارجية و`null` و`cross-site` (`src\LocalWebBridge.cs:86-111, 180-202`) — فعالة ضد CSRF من متصفح ضار، لكنها غير فعالة ضد عميل محلي (F-02).

---

## 4. توصيات الأولوية (مختصرة)

1. **فوراً (P0/P1):** إصلاح سلسلة AdminHelper (F-01): توكن غير قابل للقراءة محلياً + تفعيل فحص PID + allowlist لتواضع السكربتات؛ وإلغاء حقن توكن الـ bridge في HTML (F-02)؛ و`escapeHtml` في `renderAiDecisionFeed` (F-03)؛ ومنع ادعاء `confirmed` من payload الويب (F-04)؛ وتحويل `RunCustomScript` إلى allowlist (F-05)؛ وfail-closed للهاش في المثبت (F-06).
2. **قريباً (P2):** تقوية WebView2 settings + NavigationStarting (F-08)، توكن عبر stdin (F-09)، أنبوب عشوائي (F-10)، exact-match للطوارئ (F-11)، حماية DevWhitelist (F-12)، تحقق أسماء startup (F-13)، توحيد containment المسارات (F-14).
3. **تحسينات (P3):** fixed-time compare وparser JSON وCSP (F-15/F-17)، تصحيح P/Invoke (F-16).

*نهاية التقرير — كل الاستشهادات دقيقة لأسطر تم قراءتها والتحقق منها في ملفات المشروع فعلياً.*