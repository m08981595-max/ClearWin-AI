# FIXES_IDENTITY_LOG.md — ClearWin 2.7.7 (SECURITY-FIX2: N-01 / N-02 / N-04-visibility)

تاريخ التنفيذ: 2026-12-10 — نطاق الكتابة الحصري: `src\AdminHelper\AdminHelperProgram.cs` و`AgentHost\Program.cs` (لم يُعدَّل `HelperIpc.cs` أو `AdminSessionManager.cs` أو أي ملف خارج النطاق).
Date: 2026-12-10 — Exclusive write scope: `src\AdminHelper\AdminHelperProgram.cs` and `AgentHost\Program.cs` only (`HelperIpc.cs`, `AdminSessionManager.cs` and everything else untouched).

القيود المحترمة: C# 7.3 فقط، جميع التغييرات موسومة `// SECURITY-FIX2 N-xx`، لا بناء ولا git، توافق الـ public APIs كامل (تم فحص المستدعيات).

---

## FIX 1 — N-02: هوية عميل الـ helper لم تعد بالاسم فقط (Trusted-root path enforcement)

**English:** The client allowlist in `IsAuthorizedClient` previously accepted any process whose
`ProcessName` was `clearwin`/`agenthost` — trivially bypassed by renaming any binary. Now, after
the name gate passes, the helper resolves the connecting process's FULL image path server-side via
`OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `QueryFullProcessImageNameW` (never from
client-supplied data) and rejects fail-closed unless the path lies under a trusted root derived
from the helper's own location (`Assembly.GetExecutingAssembly().Location`): the helper's directory
or its parent (install root). Rejections are logged to `Console.Error` (existing caller line) AND
appended to a dedicated `helper_rejections.log` next to the helper exe (timestamp + pid + image +
path + reason), because `ClearWinAuditLogger` is not compiled into the helper project (its csproj
includes only `AdminHelperProgram.cs`), so it is not cheaply reachable. The token/handshake flow
and the `--parent <pid>` exact-match branch are unchanged.

**عربي:** قائمة السماح لعملاء الـ helper كانت تقبل أي عملية اسمها `clearwin`/`agenthost` — والثغرة
تُختراق بسهولة بإعادة تسمية أي ملف. الآن، بعد نجاح فحص الاسم، يحل المساعد المسار الكامل لعملية
الاتصال من جهة الخادم عبر `OpenProcess` + `QueryFullProcessImageNameW` (لا يثق بأي مسار يرسله
العميل)، ويرفض رفضاً مغلقاً (fail-closed) إلا إذا كان المسار تحت جذر موثوق محسوب من موضع المساعد
نفسه (`Assembly.GetExecutingAssembly().Location`): مجلد المساعد أو مجلد والدته (جذر التثبيت).
كل رفض يُسجَّل في `Console.Error` (سطر المستدعي الموجود) بالإضافة إلى ملف تدقيق مخصص
`helper_rejections.log` بجانب ملف المساعد التنفيذي (طابع زمني + pid + اسم الصورة + المسار + السبب)،
لأن `ClearWinAuditLogger` غير مُصرَّف داخل مشروع الـ helper (csproj يضم `AdminHelperProgram.cs`
فقط) أي أنه غير متاح بأرقة. تدفق التوكن/المصافحة وفرع التطابق التام مع `--parent <pid>` لم يتغيرا.

### التغييرات (file:line)

| # | الملف | الأسطر | التغيير |
|---|-------|--------|---------|
| 1 | `src\AdminHelper\AdminHelperProgram.cs` | :24-38 | P/Invoke جديد: `OpenProcess`، `QueryFullProcessImageNameW`، `CloseHandle` + ثابت `PROCESS_QUERY_LIMITED_INFORMATION = 0x1000` |
| 2 | `src\AdminHelper\AdminHelperProgram.cs` | :325-335 | تعليق توضيحي على `AllowedClientImages`: الاسم أصبح بوابة أولى فقط وليس هوية كافية |
| 3 | `src\AdminHelper\AdminHelperProgram.cs` | :360-403 | `IsAuthorizedClient`: فرع الـ allowlist الآن يفرض أيضاً (أ) إمكانية حل مسار صورة العميل (`CLIENT_IMAGE_PATH_UNRESOLVABLE` عند الفشل) و(ب) احتواء المسار تحت جذر موثوق (`CLIENT_IMAGE_OUTSIDE_TRUSTED_ROOT`) — كلاهما fail-closed + تسجيل رفض |
| 4 | `src\AdminHelper\AdminHelperProgram.cs` | :405-440 | `IsUnderTrustedRoot` (جديدة): الجذور = مجلد المساعد + والدته، مقارنة مسارات مُطبَّعة case-insensitive مع فاصل مسار؛ لا توسيع لـ `%LOCALAPPDATA%\ClearWin` عموماً (يمنع ثقب الانتحال في التثبيت الجماعي تحت Program Files) |
| 5 | `src\AdminHelper\AdminHelperProgram.cs` | :442-465 | `TryGetProcessImagePath` (جديدة): حل المسار الكامل عبر kernel32 مع إغلاق المقبض دائماً |
| 6 | `src\AdminHelper\AdminHelperProgram.cs` | :467-491 | `LogClientRejection` (جديدة): appending إلى `helper_rejections.log` بجانب exe المساعد |

ملاحظة سلوكية: المسار الناجح لم يعد `IMAGE_ALLOWLIST_OK` مجرداً بل `IMAGE_ALLOWLIST_OK:<image> @<path>`
(سلسلة detail داخلية فقط — لا alters wire protocol ولا الردود JSON).

---

## FIX 2 — N-01: إيقاف squatting الأنبوب القديم في الرفرف (AgentHost) → منع تسريب التوكن التلقائي

**English:** `AgentHost\Program.cs` hardcoded `HelperPipeName = "ClearWinAgentHost"` and, at every
logon (Run key `ClearWinAgent`), connected to that fixed name and SENT the real admin token from
`agenthost_helper.token` to whoever listened — a same-user squatter harvested the token
automatically. Fixed: the tray now resolves the pipe name the SAME way the app does — reading the
per-install random name published by `register-helper-task.ps1` to
`%LOCALAPPDATA%\ClearWin\agenthost_helper.pipe` (the exact file/name used by
`AdminHelperClient.ResolvePipeName` in `src\HelperIpc.cs:25-40`). If the file is missing,
unreadable, malformed, over-length, non-pipe-safe, or equals the legacy constant, admin-via-helper
is skipped entirely (fail-closed, logged once to `agenthost.log` via `WriteHostLog`) — the token is
NEVER sent to a pipe whose name did not come from the trusted published file. The legacy constant
is retained only as a documented API-compat reference (`LegacyHelperPipeName`) and is explicitly
rejected if it ever appears in the published file.

**عربي:** كان `AgentHost\Program.cs` يثبّت `HelperPipeName = "ClearWinAgentHost"` ويتصل عند كل
تسجيل دخول (مفتاح Run ‏`ClearWinAgent`) بالاسم الثابت ويُرسل التوكن الإداري الحقيقي من
`agenthost_helper.token` إلى من يستمع فعلاً — فأي عملية same-user تستحوذ على الاسم (squatting)
تحصد التوكن تلقائياً. الإصلاح: الرفرف الآن يحل اسم الأنبوب بنفس طريقة التطبيق — قراءة الاسم
العشوائي المنشور من `register-helper-task.ps1` في `%LOCALAPPDATA%\ClearWin\agenthost_helper.pipe`
(نفس الملف/الاسم المستخدم في `AdminHelperClient.ResolvePipeName` داخل `src\HelperIpc.cs:25-40`).
إذا غاب الملف أو تعذر قراءته أو كان تالفاً/طويلاً/يحتوي محارف غير صالحة أو مساوياً للثابت القديم:
تُعطَّل ميزة admin-via-helper كلياً (fail-closed، تسجيل مرة واحدة في `agenthost.log`) — ولا يُرسَل
التوكن أبداً إلى أنبوب لم يأتِ اسمه من ملف النشر الموثوق. الثابت القديم حُافظ عليه كمرجع توافق
API موثق (`LegacyHelperPipeName`) ويُرفض صراحةً إن ظهر في ملف النشر.

### التغييرات (file:line)

| # | الملف | الأسطر | التغيير |
|---|-------|--------|---------|
| 1 | `AgentHost\Program.cs` | :36-43 | استبدال `HelperPipeName` بـ `LegacyHelperPipeName` (مرجع توافق فقط، ممنوع الاتصال به) + علم `_helperPipeMissingLogged` للتسجيل مرة واحدة |
| 2 | `AgentHost\Program.cs` | :45-72 | `ResolvePublishedHelperPipeName` (جديدة): تقرأ `agenthost_helper.pipe`، تتحقق (طول ≤ 64، محارف آمنة، ليست القيمة القديمة)، وترجع `null` عند أي فشل |
| 3 | `AgentHost\Program.cs` | :277-328 | `TryConnectHelperAsync`: الاتصال وإرسال التوكن يتمان فقط داخل فرع `pipeName != null`؛ فرع الغياب يكتب رسالة fail-closed ويسجل مرة واحدة في `agenthost.log` ثم `_adminConnected = false` (لا fallback للثابت أبداً) |

ملاحظة توافقة: عند غياب ملف النشر، القائمة تعرض "Connecting/Unavailable" وتُستعاد علامة
`AdminViaHelper` عند فشل نقر المستخدم (سلوك `_adminRevertRequested` الموجود) — لا Message box
تلقائي عند الإقلاع.

---

## FIX 3 — N-04 (رؤية البوابة المعطلة): تحذير صريح مرة واحدة عند غياب tweak_manifest.sha256

**English:** `VerifyTweakScriptIntegrity` returned `true` silently when the manifest was absent —
the integrity gate was inert on every real install with no diagnostic trace. Behavior is kept
backward-compatible (NO fail-closed on absence — existing installs would break until the other
agent's manifest-generation tooling ships), but now an explicit ONE-TIME warning is written to
`Console.Error` and appended to the shared helper log `%LOCALAPPDATA%\ClearWin\logs\agenthost.log`
(prefixed `[WARN] AdminHelper:`), making the inert gate visible in diagnostics. The manifest
parsing code (format `<SHA256-HEX> <target>\<scriptName>`, `#` comments, fail-closed on missing
entry or IO error) is byte-for-byte unchanged.

**عربي:** كانت `VerifyTweakScriptIntegrity` ترجع `true` بصمت عند غياب الـ manifest — أي أن بوابة
السلامة كانت معطلة (inert) في كل تثبيت فعلي دون أي أثر تشخيصي. أُبقي السلوك متوافقاً معاً
(لا fail-closed عند الغياب — لأن كل التثبيتات الحالية ستنتكس حتى تصل أدوات توليد الـ manifest
للمهندس الآخر)، لكن الآن يُكتب تحذير صريح مرة واحدة في `Console.Error` ويُضاف إلى سجل المساعد
المشترك `%LOCALAPPDATA%\ClearWin\logs\agenthost.log` ببادئة `[WARN] AdminHelper:`، فتصبح البوابة
المعطلة مرئية في التشخيص. كود تحليل الـ manifest (الصيغة `<SHA256-HEX> <target>\<scriptName>`،
تعليقات `#`، الإغلاق الفاشق عند غياب الإدخال أو خطأ IO) لم يتغير حرفياً.

### التغييرات (file:line)

| # | الملف | الأسطر | التغيير |
|---|-------|--------|---------|
| 1 | `src\AdminHelper\AdminHelperProgram.cs` | :972-983 | فرع غياب الـ manifest في `VerifyTweakScriptIntegrity` يستدعي `WarnManifestMissingOnce` قبل `return true` (السلوك الخارجي كما هو) |
| 2 | `src\AdminHelper\AdminHelperProgram.cs` | :1017-1045 | `WarnManifestMissingOnce` + العلم `_manifestAbsentWarned` (جديدة): تحذير مرة واحدة إلى Console.Error وagenthost.log |

---

## فحص توافق المستدعيات (Caller-compat verification)

**English / عربي:** No public signature changed. Verified callers:

- `src\UnitTests.cs:2539-2648, 4206-4247` — يستخدم `AdminHelperProgram.ProcessPrivilegedRequest`،
  `ValidateHandshake`، `ExtractJsonField` و`AdminSessionManager.ParseHelperResponse`: كلها كما هي
  (لم تُمسَّ). `IsAuthorizedClient` و`VerifyTweakScriptIntegrity` خاصّان (private) — لا اختبار
  يلمسهما مباشرة (تأكدنا بالـ grep).
- `src\SmartAgent.HybridAI.cs:1088-1095` — يستخدم `AdminHelperClient.IsHelperEnabled/Log/RequestElevatedKillAsync`:
  `HelperIpc.cs` لم يُعدَّل إطلاقاً.
- `MainWindow.Pages.cs / MainWindow.WebUi.cs / SmartAgent.cs / SystemRestoreHelper.cs / WebUiHost.cs / src\Program.cs`
  — كل مستدعيات `AdminSessionManager` عبر `IsAdminConnected / ExecutePrivilegedAction /
  RequestAdminElevationAsync / TerminateAdminSession / Status / StatusMessage / ExtractTopLevelJson*`:
  `AdminSessionManager.cs` لم يُعدَّل.
- `AgentHost\Program.cs` كلدي internal static؛ التغييرات داخلية (ثابت خاص + دالتان خاصتان).
  `ClearWinAgentHost` الثابت لم يعد مستخدماً بالاتصال في أي مسار (grep مؤكد).
- ملاحظة خارج النطاق: `HelperIpc.cs:39` ما زال يحتوي fallback للاسم القديم عند غياب ملف النشر
  (النقطة الثالثة من N-03) — لم يُطلب في هذه المهمة ولم يُلمس احتراماً لنطاقات Engineers الآخرين.

**Constraints honored:** C# 7.3 syntax only (no modern constructs); every change tagged
`// SECURITY-FIX2 N-01/N-02/N-04`; no builds run; no git operations; no files outside the
exclusive write scope modified.