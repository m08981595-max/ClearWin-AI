# FIXES_TIMER_MANIFEST_LOG.md — سجل إصلاحات المؤقتات اللاصقة + كتالوج سلامة الـ Tweaks

**التاريخ:** 2026-12-10 · **المُنفِّذ:** وكيل `fixer-timer-manifest`
**المرجعان:** REVIEW_V2_STABILITY.md (الخطر #2 — sticky timer owners) و REVIEW_V2_SECURITY.md (N-04 — manifest غير مُولَّد)
**القيود:** C# 7.3 / .NET 4.7.2، لا builds، لا git، PowerShell 5.1. نطاق الكتابة حصري: `src\SmartAgent*.cs` (ما عدا ToolTraining) + `tools\Generate-TweakManifest.ps1` + سكربتات التثبيت الثلاثة. **لم يُلمَس** AdminHelper/HelperIpc/AdminSessionManager/AgentHost (قراءة فقط).

---

## JOB 1 — ملاك المؤقت اللاصقة (Sticky timer owners) — `// STABILITY-FIX2 sticky-timer`

### 1.1 الإصلاح المضاف (SmartAgent.cs)

أُضيفا دالتان مساعدتان خاصتان (خاصتان جديدتان، لا تغيير في أي API عام — grep تأكد أن الملاك غير مستخدم خارج الفئة):

- `ReleaseGameTimerOwners()` — `SmartAgent.cs:6789-6799`: تُحرّر الملاك الأربعة العابرة الخاصة باللعب: `SmartAgent.BoostGamePriority`، `SmartAgent.BalanceGameLoad`، `SmartAgent.FpsLock`، `SmartAgent.MicroOpt`.
- `ReleaseDesktopTimerOwner()` — `SmartAgent.cs:6801-6805`: تُحرّر `SmartAgent.DesktopSmoothness`.

`Release` idempotent لكل مالك (`TimerResolutionManager.cs:88-91`)، لذا التداخل مع مسارات `ReleaseAll` الموجود آمن ولا يحدث double-release ضار.

### 1.2 زوج Acquire/Release المضاف (file:line بعد التعديل)

| المالك (Acquire) | Acquire site | Release المضاف | مسار التحرير |
|---|---|---|---|
| `SmartAgent.BoostGamePriority` | `SmartAgent.cs:4916` | `SmartAgent.cs:6718` (عبر `ReleaseGameTimerOwners`) | `UpdateAppMode`: الخروج من Gaming (خروج اللعبة / إرجاع الوضع) |
| `SmartAgent.BalanceGameLoad` | `SmartAgent.cs:5189` | `SmartAgent.cs:6718` (نفس الدالة) | نفسه |
| `SmartAgent.FpsLock` | `SmartAgent.cs:5284` | `SmartAgent.cs:6718` (نفس الدالة) | نفسه |
| `SmartAgent.MicroOpt` | `SmartAgent.ContinuousOptimization.cs:202` | `SmartAgent.cs:6718` (نفس الدالة) | نفسه — micro-opt الـ TimerResolution لا يُولَّد إلا أثناء `IsGame`، فالتحرير عند خروج اللعبة هو الزوج الصحيح |
| `SmartAgent.DesktopSmoothness` | `SmartAgent.cs:5014` | `SmartAgent.cs:6733` (عبر `ReleaseDesktopTimerOwner`) | `UpdateAppMode`: الخروج من Desktop (بدء لعبة / Idle / Battery) |
| (كلما سبق) | — | `SmartAgent.cs:1208-1209` | `SetMode(AgentMode.Off)` — إيقاف الوكيل الذكي من أي مسار UI/WebUi |
| (كلما سبق) | — | `SmartAgent.cs:4553-4554` | دخول Safe Mode (كتابة `_mode = Off` مباشرة دون `SetMode` عند تجاوز عتبة الفشل) |

المسارات الموجودة مسبقاً لم تتغير وتبقى صحيحة: `EmergencyStopAllOptimizations` → `ReleaseAll` (`:1380`)، و`Stop` → `ResetTimerResolution` → `ReleaseAll` (`:6772`)، و`SmartAgent.Adaptive` مقترن أصلاً في `ApplyAdaptiveTimerResolution` (`:6748/6752/6756`).

### 1.3 سلوك مسار اللعب (مطلوب في المهمة)

أثناء وجود لعبة نشطة تظل `BoostGamePriority/BalanceGameLoad/FpsLock/MicroOpt` محتلة للـ 0.5ms لأن `UpdateAppMode` لا تُغيّر الوضع من Gaming إلا فعلاً عند خروج اللعبة؛ وأي قرار لاحق يعيد Acquire فوراً (إعادة الاحتفاظ by-Owner في المدير تحدّث القيمة في المكان). التحرير يحدث فقط عند `oldMode == Gaming && desired != Gaming` (بما فيه الرجوع إلى Battery عند بطارية <20% غير مشحونة — وهو إرجاع مقصود بتصميم نظام الوضع، متسق مع تحرير `Adaptive` في نفس الحالة).

### 1.4 بقايا موثقة (لم تُلمَس عمداً)

- `MainWindow.Boot` (`MainWindow.cs:755`، تحرير عند `Closed:607` فقط): خارج نطاق الكتابة هذا (ملفات MainWindow يملكها وكيل آخر/تأجيل منفصل). توصية المراجعة: جعله مؤقتاً أو تخفيضه إلى 10000 على Desktop.
- `SmartAgent.ToolTraining.cs:824-831, 864`: تجاوز مباشر لـ `NtSetTimerResolution` — بند مؤجل صراحة (لا يُلمَس حسب أمر المهمة).
- تحرير `FpsLock` عند تعافي FPS إلى ≥60 (دون خروج اللعبة): **تُرك عمداً** — المسار غامض (قد يحرر داخل لعبة نشطة فيسبب micro-stutter، وهو عرض F1 الأصلي)؛ الزوج الآمن الوحيد هو خروج اللعبة/إيقاف الوكيل، وقد فُعل.
- `RestoreFramePacing` (`SmartAgent.FramePacing.cs:465`): فُحص — لا يستحوذ ولا يُحرر أي token في `TimerResolutionManager` (يعدل refresh rate/تأثيرات بصرية فقط)، فلا زوج مطلوب.

---

## JOB 2 — توليد كتالوج `tweak_manifest.sha256` (تخفيف N-04)

### 2.1 الصيغة المطابقة للتحقق (مطابقة بايت-ببايت لكود القارئ)

المصدر (قراءة فقط): `AdminHelperProgram.cs` — `VerifyTweakScriptIntegrity:833-872` + الاستدعاء `:763-773` + اكتشاف جذر الـ tweaks `:705-722`:

- **الموقع:** `Directory.GetParent(targetDir)` + `"tweak_manifest.sha256"` أي **جذر مجلد الـ tweaks نفسه** (`<tweaksRoot>\tweak_manifest.sha256`).
- **سطر الإدخال:** `<SHA256-HEX-UPPERCASE> <target>\<scriptName>` — فاصل **مسافة واحدة** (التحقق يقسم على أول مسافة `IndexOf(' ')`).
- **التجزئة:** SHA-256 على بايتات الملف، نص upper-case بلا شرطات (`BitConverter.ToString(...).Replace("-","").ToUpperInvariant()`؛ و`Get-FileHash` يعطيها أصلاً بهذه الصورة).
- **المسار:** نسبي لجذر الـ tweaks، فواصل `\`، حروف صغيرة (المتحقق يحوّل `/`→`\` ويصغّر قبل المقارنة مع `targetName + "\" + scriptLower`).
- **التجاهل:** الأسطر الفارغة وبدء `#` تُتجاهل. **Fail-closed:** وجود manifest بلا إدخال للسكربت = فشل، لذا الأداة تحفظ **كل ملفات** الجذر (apply/undo/unapply/check/meta.json وأي نسخ متداخلة) ولا تكتب manifest فارغاً.
- **الترميز:** UTF-8 **بدون BOM** عبر `[System.IO.File]::WriteAllLines` (متوافق مع `File.ReadAllLines`).

### 2.2 الأداة والنتائج على هذا الجهاز

الأداة الجديدة: `tools\Generate-TweakManifest.ps1` (PowerShell 5.1، معامل `-TweaksRoot` و`-ManifestPath`،افتراضي `<engine>\Resources\tweaks`).

| الجذر | Manifest الناتج | عدد الإدخالات |
|---|---|---|
| `ENGINE\Resources\tweaks` | `ENGINE\Resources\tweaks\tweak_manifest.sha256` | 106 |
| `%LOCALAPPDATA%\ClearWin\Resources\tweaks` | `...\tweaks\tweak_manifest.sha256` | 212 (يشمل النسخة المتداخلة `tweaks\tweaks\...` الموجودة فعلاً في التثبيت — إدخالاتها بثلاث مقاطع لا تطابق أبداً ولا تضر) |

**عينة إدخال (مطابقة للصيغة):**

```
12ED51CABE4E22780A939F93E06ABA6D12F3BBB72B269AD15AF8A3DCF9C7F37F align-taskbar-left\apply.ps1
```

### 2.3 التحقق من قابلية التحليل (محاكاة كود المتحقق)

شُغّلت محاكاة حرفية لمنطق القراءة في `VerifyTweakScriptIntegrity` (trim → تخطي فارغ/`#` → تقسيم على أول مسافة → uppercase hash → lowercase + `/`→`\` للمدخل → إعادة تجزئة كل ملف ومقارنة):

- ENGINE: entries=106، checked=106، **failures=0**
- LOCALAPPDATA: entries=212، checked=212، **failures=0**

(ملاحظة: `TweakBackupEngine.ps1` الموجود على جذر الـ tweaks يُخزن كـ `tweakbackupengine.ps1` بلا فاصل بادئ؛ المتحقق لا يستعلم عنه أصلاً لأن target دائماً مجلد فرعي — لا خطر fail-closed.)

### 2.4 تغييرات المثبتات (بعد نسخ الملفات وقبل الاكتمال)

- `Install-ClearWin-PerUser.ps1`: دالة جديدة `New-TweakManifestCatalog` تُستدعى في `Main` بعد `Copy-ApplicationFiles` مباشرة؛ تولّد manifest في `$InstallDir\Resources\tweaks`. غير قاتلة: عند غياب الأداة/الفشل تسجّل `SECURITY WARNING` وتكمل (المتحقق يتجاهل الغياب كسلوك توافق قديم — لكن التثبيت يفقد حماية السلامة، لذا التحذير صريح).
- `Install-ClearWin.ps1`: نفس الدالة نفس الموضع (تحت Program Files، بصلاحيات المسؤول).
- `Install-ClearWin.bat`: خطوة احتياطية بعد استدعاء `Install-ClearWin.ps1` تشغّل الأداة على `%ProgramFiles%\ClearWin\Resources\tweaks` إن وجد (idempotent لإعادة التشغيل/التثبيت الجزئي).
- فحص parsing للقوى: الثلاثة مرّوا عبر `[Parser]::ParseFile` بلا أخطاء.

### 2.5 الخطر المتبقي (موثق في كود المتحقق نفسه `:763-768`)

الـ manifest يقع **بجانب** مجلد الـ tweaks؛ من يملك كتابة على المجلد (تثبيت per-user) يمكنه نظرياً إعادة كتابة الاثنين معاً. الحماية الكاملة تنقل الكتالوج إلى موقع admin-only (`%PROGRAMDATA%`) — يتطلب تعديل `VerifyTweakScriptIntegrity` وهو **خارج نطاق الكتابة هذا** (لم يُعدَّل).

---

## English summary

**JOB 1 (sticky timers, P1):** Added two private release helpers in `SmartAgent.cs` (`ReleaseGameTimerOwners` :6789, `ReleaseDesktopTimerOwner` :6801, tagged `// STABILITY-FIX2 sticky-timer`) and wired matching `TimerResolutionManager.Release` calls on every revert path inside the exclusive scope: `UpdateAppMode` Gaming→non-Gaming (:6718, releases BoostGamePriority/BalanceGameLoad/FpsLock/MicroOpt acquired at :4916/:5189/:5284/ContinuousOptimization.cs:202) and Desktop→non-Desktop (:6733, releases DesktopSmoothness acquired at :5014), `SetMode(AgentMode.Off)` (:1208-1209), and Safe-Mode entry (:4553-4554). Gaming keeps 0.5ms while a game is active (tokens re-acquired by the next decision; release only fires on actual mode revert). Release is idempotent, so overlap with existing `ReleaseAll` shutdown paths is safe. Remaining by design/scope: `MainWindow.Boot` (MainWindow.cs out of write scope), ToolTraining direct-P/Invoke bypass (deferred item), and no per-FPS-recovery release of FpsLock (ambiguous — could stutter mid-game; documented instead of guessed). `RestoreFramePacing` touches no timer token — no pair needed. No public API changed; C# 7.3 compatible.

**JOB 2 (N-04 manifest):** Created `tools\Generate-TweakManifest.ps1` (PS 5.1) writing `tweak_manifest.sha256` at the tweaks root in the verifier's exact format (`<UPPER-SHA256-HEX> <target>\<script>`, single space, lowercase backslash relative paths, `#`/blank skipped, UTF-8 no BOM, covers every file so the fail-closed verifier never rejects an existing script). Generated for both installs on this machine: ENGINE (106 entries) and `%LOCALAPPDATA%\ClearWin` (212 entries). Verified by simulating `VerifyTweakScriptIntegrity`'s reading code: 106/106 and 212/212 hashes match, 0 failures. Sample entry: `12ED51CABE4E22780A939F93E06ABA6D12F3BBB72B269AD15AF8A3DCF9C7F37F align-taskbar-left\apply.ps1`. Installers `Install-ClearWin-PerUser.ps1`, `Install-ClearWin.ps1` (new `New-TweakManifestCatalog` after file copy, non-fatal with explicit SECURITY WARNING) and `Install-ClearWin.bat` (idempotent belt-and-braces step) updated; all parse-checked. Residual documented: manifest sits next to the (per-user writable) tweaks folder — full protection needs an admin-only catalog location, which requires editing AdminHelperProgram.cs (out of scope).

*لم يُعدَّل أي ملف خارج نطاق الكتابة الحصري؛ لا builds ولا git commits.*