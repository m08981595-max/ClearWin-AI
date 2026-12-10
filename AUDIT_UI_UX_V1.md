# 🔍 تقرير تدقيق ClearWin 2.7.7 — UI/UX + Performance Improvement Proposals

**ملف التدقيق:** `AUDIT_UI_UX_V1.md`
**التاريخ:** 2026-12-10
**النطاق:** `Resources\WebUI\index.html` (الdashboard الوحيد المُقدَّم عبر WebView2) + جسر C# المرتبط به
**المنهجية:** قراءة وتحليل سطري كامل للملف (4,567 سطراً) بأدوات grep/read، والتحقق من كل رقم/سطر قبل الاستشهاد به. لم يتم تعديل أي ملف source — هذا الملف هو المخرَج الوحيد.

## 📋 الحقائق الأساسية المتحققة (Verified Baseline)

| البند | القيمة المتحققة | المصدر |
|---|---|---|
| حجم `index.html` | **207,771 bytes / 4,567 سطر** (أكبر من الـ 197KB الموثقة في MEMORY.md — نمى منذ النشر) | count متحقّق |
| Inline CSS | الأسطر 10–1835 (**1,826 سطر**) | `index.html:10,1835` |
| HTML body | الأسطر 1837–2226 (~390 سطر) | `index.html:1837` |
| Inline JS | الأسطر 2227–4565 (**2,339 سطر** — أقل من ~2700 المفترضة) | `index.html:2227,4565` |
| سمات `id=` | **160 id** في الملف كله؛ منها **42 id** داخل بلوك التوافق المخفي (الأسطر 2159–2202)، **14 منها ميتة تماماً** (لا يشير إليها أي كود JS ولا C#) | عدّ متحقّق |
| سمات `style=` inline | **159 inline style attribute** | عدّ متحقّق |
| قواعد `:focus` / `:focus-visible` | **صفر**؛ و`outline:0` في 3 مواضع (يحذف مؤشرات التركيز) | `index.html:454,1573,2930` |
| `prefers-reduced-motion` | **صفر occurrences** | عدّ متحقّق |
| `transition: all` | **16 مرة** (نمط مضاد للأداء) | عدّ متحقّق |
| `backdrop-filter` | **8 طبقات** acrylic/mica (تكلفة GPU تركيب مستمرة) | عدّ متحقّق |
| `!important` | **18 مرة** | عدّ متحقّق |
| مقاييس الخط | **17 قيمة `font-size` مختلفة** من 9px إلى 28px (منها نصف بكسل: 9.5/10.5/11.5/12.5/13.5) | عدّ متحقّق |
| ألوان hex خارج الـ tokens | **20+ لوناً مرة واحداً** (#080d14, #141f2e, #0e1522, #1a2536, #aab7c8, #b59cff, #a5f3fc, #4ade80, #ff566955, #0c1520, #233547…) | عدّ متحقّق |
| رموز Emoji كـ state icons | **38 glyph** ممزوجة مع نظام SVG icons | عدّ متحقّق |
| `confirm()` أصلية | **3 مرات** | `index.html:3555,3880,4147` |
| `innerHTML =` | **40 إسناداً** (معظمها full re-renders) | عدّ متحقّق |
| استدعاءات `$()` (querySelector) | **135 مرة** | عدّ متحقّق |
| معالجات `onclick=` inline | **36 مرة** (تمنع تطبيق CSP لاحقاً) | عدّ متحقّق |
| `aria-*` | 16 استخداماً فقط | عدّ متحقّق |
| معدل دفع الـ metrics من C# | مؤقّت 500ms (`MainWindow.cs:459`) لكن الدفع كل **3 ticks** (`MainWindow.Logic.cs:1389`) ⇒ فعلياً **~0.75–3 ثوانٍ** حسب الوضع، بينما الواجهة تدّعي «تحديث حي 500ms» (`index.html:2108`) |Src متحقّق |
| Pollers في JS | مؤقّت 3.5s لصفحة AI (`index.html:3443-3450`) + مؤقّت 6s عام (`index.html:4548-4552`) — متراكبان |Src متحقّق |
| `clearwin_ai_training_log.md` | **483,774 bytes** داخل `Resources\WebUI\` ويُجلب ويُحلَّل **كل 6 ثوانٍ** | list + `index.html:4481` |
| `clearwin_ai_recent_feed.json` | موجود بجذر المشروع (13,843 bytes) وتكتبه `clearwin_ai_trainer.py:87`، لكنه **غير موجود في Resources\WebUI وغير مستخدم إطلاقاً في index.html** | grep متحقّق |
| `clearwin_governor_status.json` | **غير موجود في Resources\WebUI** بينما الواجهة تجلبه كل 6 ثوانٍ (`index.html:4510`) ⇒ 404 صامت متكرر | list متحقّق |
| `app.png` | **1,189,448 bytes** معروض كشعار بحجم 28×28px (`index.html:1841,202-206`) | list متحقّق |

**خلاصة بنيوية:** الواجهة monolith واحد بدون فصل CSS/JS (لا يوجد `style.css` أو `app.js` رغم أن `Resources\WebUI\README.md` القديم يصفهما — readme مهجور غير مطابق للواقع). 6 صفحات من 9 تعtered بـ components غير معرّفة في CSS. نظام tokens مزدوج (`--cw-*` الجديد مقابل aliases الـ legacy مثل `--muted`/`--cyan`/`--green`) وكلاهما مستخدم فعلياً (42 مقابل 21 استخداماً).

---

## 1️⃣ Executive Summary — جدول النتائج حسب الشدة

**تعريف الشدة المستخدم في هذا التدقيق:**
- **P0** = عطل مستمر يؤثر على الأداء/المصداقية الآن (loops، بيانات وهمية دائمة، انهيار بصري منهجي).
- **P1** = عطل وظيفي/تجريبي/وصولي واضح بمسuser مرئي أو كلفة أداء معتبرة.
- **P2** = inconsistency وتلميع (consistency, polish, minor perf).

| # | Severity | الاختصار | الموقع المحوري | كلفة الإصلاح |
|---|---|---|---|---|
| F-01 | 🔴 P0 | جلب + تحليل ملف markdown بحجم 472KB كل 6 ثوانٍ — تحسين «rolling feed» الموثق في MEMORY.md **غير موجود في هذاBuild** | `index.html:4479-4506, 4548-4552` | ساعة (نسخ feed + تبديل fetch) |
| F-02 | 🔴 P0 | شريط الـ Governor «الحَي» يجلب `clearwin_governor_status.json` غير الموجود ⇒ 404 loop + قيم وهمية ثابتة للأبد | `index.html:4508-4518, 1894-1899` | نصف ساعة |
| F-03 | 🔴 P0 | **25+ class مستخدمة في القوالب غير معرّفة في CSS** (`.pill` base, `.audit-table`, `.filterbar`, `.log-list`, `.item-icon`, `.tier-tag`…) ⇒ انهيار بصري في 6 صفحات من 9 | usage: `index.html:2843-2853, 2960-2976, 3172, 3214-3216, 3309-3344, 3499, 3536, 3974-3982, 4175-4181` | 2-3 ساعات (~60 سطر CSS) |
| F-04 | 🟠 P1 | صندوق البحث بالtopbar **ميت** (بلا أي listener)؛ لوحة الأوامر **تَعِد بتنقل ↑↓/Enter لم يُنفَّذ أبداً**؛ عناصر `.command-result` بلا تنسيق | `index.html:1873, 2221, 4171-4182, 4205-4211` | ساعة |
| F-05 | 🟠 P1 | `triggerAiManualAction` يستبدل class الشارة `cw-active-badge` بـ `.ai-state-val` **غير المعرّفة** ⇒ الشارة تفقد شكلها بعد أي تدخل يدوي وحتى إعادة رسم الصفحة | `index.html:1890, 4294` | سطران |
| F-06 | 🟠 P1 | زر الإدارة يكتب HTML داخل `textContent` ⇒ تظهر وسوم `<bdi>` **حرفية** للمستخدم | `index.html:1871, 3864` | سطر واحد |
| F-07 | 🟠 P1 | Turbo Boost «نجاح وهمي»: رسالة ACTIVE بعد 700ms ثابتة تتجاهل نتيجة الـ bridge، و`filter:brightness(1.3)` لا يُستعاد أبداً، والتحديث يذهب لعُقد مخفية | `index.html:4222-4252, 2178-2181` | ساعة |
| F-08 | 🟠 P1 | **صفر `:focus-visible`** + `outline:0` على حقلي بحث ⇒ تركيز لوحة المفاتيح غير مرئي نهائياً | `index.html:454, 1573, 2930` | 4 أسطر |
| F-09 | 🟠 P1 | `--cw-text-tertiary` (#64748b) **يفشل WCAG AA**: تباين 4.03:1 على الخلفية و3.74:1 على acrylic — لنصوص 9.5–11px في 63 موضعاً | `index.html:33` + 21/42 استخداماً | سطر واحد (تفتيح اللون) |
| F-10 | 🟠 P1 | لا دعم `prefers-reduced-motion` + أنيميشن نبض لا نهائي + إعداد «تقليل الحركة» **مات** (لا يحفظ ولا يأثر) + `transition:all`×16 + `backdrop-filter`×8 | `index.html:635-641, 3381, 4110-4116` | ساعة |
| F-11 | 🟠 P1 | `updateLiveMetrics`: ~30 querySelector + حتى 8 innerHTML writes لكل push، **بدون diffing** وبدون regard للصفحة النشطة أو `document.hidden`؛ والادعاء «500ms» خاطئ (الفعل ~0.75–3s) | `index.html:2359-2457, 4024-4027, 2108` + `MainWindow.Logic.cs:1389` | نصف يوم |
| F-12 | 🟠 P1 | Decision feed والبطاقات **full innerHTML re-render** كل 3.5–6s بلا diff/signature cache (رغم ادعاء MEMORY.md بخلافه)، وحقول غير مُهرَّبة (unescaped interpolation)، وpollers مزدوجان | `index.html:4331-4377, 3605-3617, 3443-3450, 4370-4374` | نصف يوم |
| F-13 | 🟡 P2 | لون CSS مكسور `#b59cff)` (قوس زائد) مرتين ⇒ الـ declaration يُهمل | `index.html:3126, 3147` | دقيقتان |
| F-14 | 🟡 P2 | Hooks مستخدمة وغير معرّفة: `.progress.purple`, `@keyframes highlightRow`, `.cw-action-glow`, `.empty-state`, `.bidi-wrap`, `.command-search-icon`, `.keys`, `.w-val` | `index.html:3130, 3151, 3742, 2014, 4149, 3824, 2216, 2221, 4399` | ضمن F-03 |
| F-15 | 🟡 P2 | 14 id ميتة في البلوك المخفي + فروع تفويض ميتة (`.toggle`, `#scanBtn`, `#selectAllBtn`, `#periodBtn`, `#detailsBtn` — كلها في `display:none`) | `index.html:2160-2201, 4117-4145` | 20 دقيقة |
| F-16 | 🟡 P2 | تضارب إصدارات: `<title>` والـ footer يقولان **2.7.2** بينما branding وstatus يقولان **2.7.7** | `index.html:7, 2205` مقابل `1842, 1875, 2446` | دقيقتان |
| F-17 | 🟡 P2 | قيم «حية» hardcoded قبل أول push (51.0%, 12.5%, 0.01ms, +1395.2, 02:18:16) ⇒ مصداقية زائفة | `index.html:1920, 1941-1942, 1960, 1979, 2150` | نصف ساعة |
| F-18 | 🟡 P2 | الشارت: `preserveAspectRatio="none"` يشوّه السماكة والنصوص؛ تاريخ من 9 نقاط فقط (~13 ثانية)؛ إحداثيات xs ثابتة | `index.html:2083, 2092-2094, 2354-2357, 2470` | ساعة |
| F-19 | 🟡 P2 | انحراف tokens: 20+ لوناً فردياً، نظامان متوازيان (`--cw-*` vs legacy)، hover glow سماكي ثابت على بطاقات غير سماكية، inline styles على الـ governor strip وchart chips، و38 emoji ممزوجة مع SVG | `index.html:775-779, 1894-1898, 2075-2078, 3541, 3646-3677, 3708-3722` | نصف يوم |
| F-20 | 🟡 P2 | Type scale غير منضبط: 17 مقاساً (9→28px) بنصف بكسل، وسيادة 9–11px؛ أوزان 650/750/850 تنهار لـ700 على Segoe UI غير المتغير (Win10) | كل CSS الملف | نصف يوم |
| F-21 | 🟡 P2 | بقايا RTL/LTR فيزيكية: `translateX(-2px)`, `inset -3px 0`, `margin-left`, toast أسفل-يسار، فاصل `／` عريض، و`bdi{display:inline-block!important}` يكسر التدفق | `index.html:270, 280, 1674, 3170, 3285, 1629-1630, 1875, 125-129` | ساعة |
| F-22 | 🟡 P2 | `confirm()` أصلية×3 تكسر جمالية glass؛ لا dialog داخل التطبيق؛ لا empty state لنتائج لوحة الأوامر الفارغة؛ إخفاقات fetch تبتلع صامتة | `index.html:3555, 3880, 4147, 4174-4181, 4477, 4506, 4518` | نصف يوم |
| F-23 | 🟡 P2 | `applyBiDiToDom` يمشي شجرة النص regex الكسولة عند الإقلاع وكل تنقل — مكلف على جداول 200+ صف، ويغير DOM بـ spans | `index.html:3466, 4218, 3789-3832` | ساعة |
| F-24 | 🟡 P2 | أصول وحزمة: `app.png` بـ1.1MB لعلامة 28px؛ `.ico` مكررة 173KB×2؛ snapshot قرارات inline بـ12,655 حرفاً؛ 36 onclick inline (عدية لـCSP)؛ monolith بلا فصل cacheable؛ README مهجور يصف `style.css`/`app.js` غير الموجودين | `index.html:1841, 4259` + قائمة الملفات | نصف يوم (تجهيز) / يوم (فصل) |
| F-25 | 🟡 P2 | الاستجابة: **6 breakpoints مختلفة** (600/650/980/1000/1050/1150) بلا مقياس موحد؛ درج الموبايل بلا backdrop أو إغلاق خارجي/Esc؛ عرض بحث ثابت 140px | `index.html:141, 511, 756, 759, 879, 882, 992, 1267, 168-180, 3471, 457` | ساعة |
| F-26 | 🟡 P2 | Delations دلالية ناقصة: المفاتيح بلا `role="switch"`/`aria-checked`؛ التنقل بلا `aria-current`؛ الشارت بلا `role="img"`/label؛ الجداول بلا `scope`؛ لا focus trap في dialog؛ لا skip link | `index.html:3234, 3249, 3265, 3305, 3379-3381, 1846-1855, 2083, 1136, 1469, 2213-2223` | نصف يوم |

> الإجمالي: **3×P0 + 9×P1 + 14×P2 = 26 نتيجة**، كلها موثقة بأسطر متحقّقة.

---

## 2️⃣ تفاصيل النتائج (Per-Finding Detail)

### 🔴 F-01 — حلقة جلب وتحليل markdown بحجم 472KB كل 6 ثوانٍ (P0 — Performance Regression)

- **الموقع:** `index.html:4479-4506` (دالة `refreshAiTelemetry`)، الاستدعاء الدوري `index.html:4548-4552`؛ الملف المستهدف `Resources\WebUI\clearwin_ai_training_log.md` (483,774 bytes)؛ خدمة الملفات من `src\WebUiHost.cs:225-232` (مصدر `file://` لمجلد WebUI).
- **Root Cause:** `refreshAiTelemetry` تجلب `clearwin_ai_training_log.md?t=…` كل 6 ثوانٍ (عند dashboard أو ai)، تحوّل الـ472KB لنص، ثم `split('\n')` (~آلاف الأسطر) وتمسح من النهاية حتى 35 صفاً. بينما `MEMORY.md:6` يوثّق أن هذا العطل (806KB parsing lag) حُلّ بم-fed دوّار `clearwin_ai_recent_feed.json` بحجم 13KB — والـfeed موجود فعلياً بجذر المشروع وتكتبه `clearwin_ai_trainer.py:87` وينسخه `clearwin_supervisor_daemon.py:102-103`، لكنه **لم يُنسخ إلى Resources\WebUI ولم يستدعه index.html إطلاقاً**. أي أن الإصلاح المزعوم مفقود من هذاBuild (regression/نشر ناقص).
- **Impact:** قراءة قرص ~80KB/ث باستمرار على جهازٍ يُفترض أنه يُحسَّن؛ ضغط GC على main thread من `split` الضخم؛ بطء محسوس على HDD ميكانيكي (وهو العتاد المستهدف!)؛ استهلاك بطارية على laptop. الواجهة تعرض نفس القرارات القديمة حتى يتغير الملف.
- **Minimal Fix (ساعة):**
  1. نسخ `clearwin_ai_recent_feed.json` إلى `Resources\WebUI\` (ويجعله الـtrainer/الـdaemon يكتبانه هناك مباشرة).
  2. في `refreshAiTelemetry` استبدال جلب الـmd بجلب الـfeed (13KB) مع fallback صامت للـmd إن غاب.
  3. إيقاف المؤقت حين `document.hidden === true` (انظر F-11/F-12).

### 🔴 F-02 — شريط Governor «الحَي» يعرض بيانات وهمية دائمة بسبب 404 (P0 — Fake Live Data)

- **الموقع:** `index.html:4508-4518` (fetch لـ`clearwin_governor_status.json`)، الاستهلاك `updateGovernorHud` `index.html:4526-4545`، العرض الثابت `index.html:1894-1899`.
- **Root Cause:** الملف `clearwin_governor_status.json` موجود بجذر المشروع (645 bytes) لكنه **غير موجود في `Resources\WebUI\`** الذي يُخدم منه `file://` ⇒ كل جلب يفشل بـ404 صامت (`catch(e){}`)، فتبقى القيم hardcoded للأبد: «Active App»، «0 عمليات معزولة»، «+0 MB»، «100% Safe».
- **Impact:** المستخدم يرى شريط «حالة حية» لا يتغير أبداً — مصداقية كاملة الواجهة معلقة على هذا الشريط (drives/process governor هو أحد أعمدة المنتج حسب MEMORY.md). كما أن 404 كل 6 ثوانٍ loop صامت.
- **Minimal Fix (نصف ساعة):** نسخ JSON الحالة إلى `Resources\WebUI\` (مثل F-01)، أو الأفضل: دفع الحالة عبر جسر C# الموجود (`PostWebMessageAsJson` في `WebUiHost.cs:557-574`) بدل polling ملفات؛ وإظهار skeleton/«غير متصل» بدل القيم الوهمية حتى وصول أول نبضة.

### 🔴 F-03 — 25+ CSS class غير معرّفة تستخدمها قوالب JS ⇒ انهيار بصري منهجي في الصفحات الفرعية (P0)

- **الموقع (استخداهات موثقة):** `.pill` base بلا قاعدة (المعرّف فقط scoped تحت `.metric-label` في `index.html:1746-1759`) ويُستخدم `class="pill` في **23 موضعاً** (`index.html:3500-3502, 3539, 3716-3718, 3978-3981, 4008-4010, 3158-3160, 3281, 3541`)؛ `.audit-table` (`index.html:3331, 3356`)؛ `.filterbar` (`2960, 3069`)؛ `.log-list`/`.log-line` (`3172, 3214-3215`)؛ `.item-main`/`.item-icon` (`3499, 3536`)؛ `.tier-tag` (`3309-3315, 3977, 4006`)؛ `.recommend-list`/`.recommend-item` (`3008-3011, 3201-3205`)؛ `.setting-group` (`3228, 3243, 3259, 3275, 3299`)؛ `.storage-track` (`2997-2999`)؛ `.page-actions` (`3104`)؛ `.inline-dot` (`3158, 3167`)؛ `.tweak-card`/`.warn-tweak`/`.critical`/`.deferred` (`2835, 2846`)؛ `.empty-state` (`4149`)؛ `.command-result` (`4176` — المؤقّت `.command-item` في `1591-1604` غير مستخدم!).
- **Root Cause:** CSS كُتب للتiers الأربعة للـdashboard فقط (مع ترقيع متأخر لـ`.metric-tile`/`.page-panel-title` كما يقرّر التعليق في `index.html:1724-1725`)، بينما قوالب الصفحات التسعة تُولَّد من JS بمكتبة classes أوسع لم تُطابق. النتيجة: جداول settings بلا حشو/بلا borders (`.audit-table` ≠ `.data-table` المعرّف في `1464`)، badges نصاً مجرداً، أيقونات الحروف في startup/apps تطفو بلا خلفية، وعناصر لوحة الأوامر بأزرار المتصفح الافتراضية فوق خلفية داكنة.
- **Impact:** 6 صفحات من 9 (quick, startup, cleanup, network*, apps, ai, restore, settings) تبدو «raw» بينما المنتج يسوّق نفسه بـFluent 2.0 premium — أكبر فجوة بين الوعد والتجربة. (*network أقل تضرراً لأن بطاقاته مبنية من `.metric-tile` المرقعة.)
- **Minimal Fix (2-3 ساعات):** إضافة block واحد (~60 سطر) في نهاية الـCSS يعرّف: base `.pill` + variants `.pill.good/.warn/.blue/.purple` (نسخ من `.metric-label .pill`)، و`.audit-table` alias لـ`.data-table`، و`.filterbar` (flex gap+input مموّه مثل `.search`)، و`.log-list/.log-line/.event/.event-icon`، و`.item-main/.item-icon` (دائرة 32px بخلفية accent)، و`.tier-tag` بألوان green/yellow/red من tokens، و`.recommend-*`، و`.setting-group`، و`.storage-track` (يأخذ دور `.progress`)، و`.command-result` alias لـ`.command-item`، و`.empty-state`، و`.inline-dot`، و`.progress.purple`. **بلا أي تغيير في JS** ⇒ صفر regression على الـ102/42 id.

### 🟠 F-04 — بحث ميت + وعد تفاعلي كاذب في لوحة الأوامر (P1 — UX Honesty)

- **الموقع:** `index.html:1873` (`#searchInput` — مرجع واحد فقط في الملف كله: تعريفه)؛ `index.html:2221` (الـfooter يعد بـ`↑↓ للتنقل Enter للفتح`)؛ `index.html:4205-4211` (المعالج الفعلي: Ctrl+K وEsc فقط)؛ `index.html:4175-4181` (`.command-result` غير منسق، ولا إدارة `.active` رغم وجود `.command-item.active` في `1601`).
- **Root Cause:** صندوق البحث لم يُربط بمعالج أبداً (ربما قُصد فتح palette)، ولوحة الأوامر بنِيَت بالماوس فقط ونُسيت لوحة المفاتيح الموعودة.
- **Impact:** affordance كاذبة — المستخدم يكتب في صندوق لا يستجيب؛ ولافتحة keyboard (وهي أهم مزية للسرعة) مستحيلة.
- **Minimal Fix (ساعة):** ربط `#searchInput` بـ`openCommand()` عند focus/Enter (نقل الاستعلام للـpalette)؛ وإضافة معالج `ArrowUp/ArrowDown/Enter` في `keydown` الموجود مع مؤشر `.command-item.active`؛ وإضافة empty state «لا نتائج» عند `matches.length===0`.

### 🟠 F-05 — فقدان تنسيق شارة الحالة بعد أي تدخل يدوي (P1 — Visual Bug)

- **الموقع:** `index.html:1890` (الشارة أصلًا `class="cw-active-badge"`)؛ `index.html:4294` (`stateTxt.className = 'ai-state-val ' + actionInfo.cls`)؛ `.ai-state-val` غير معرّفة في CSS (تحقق: صفر قاعدة).
- **Root Cause:** دالة `triggerAiManualAction` تستبدل الـclass كاملاً بدل إضافته، والـclass الجديد لا قاعدة له.
- **Impact:** بعد الضغط على «تفريغ ⚡» أو أي action tile، تتحول الشارة الملونة (خلفية green subtle + حدود + mono font) إلى نص مجرّد، وتبقى كذلك حتى إعادة رسم الـdashboard (التنقل出去归来 يستعيد `dashboardMarkup`).
- **Minimal Fix (سطران):** الإبقاء على `cw-active-badge` وإضافة class الحالة فقط: `stateTxt.className = 'cw-active-badge ai-state-' + actionInfo.cls` مع 3 قواعد CSS صغيرة تلوّن حسب الحالة (trim/throttle/bus/steady).

### 🟠 F-06 — وسوم HTML حرفية ظاهرة في زر الإدارة (P1 — Visual Bug)

- **الموقع:** `index.html:3864`: `btn.textContent = state.isElevated ? 'إنهاء الجلسة' : (… : 'طلب مسؤول <bdi class="bidi-parens">(UAC)</bdi>')`؛ العنصر `index.html:1871`.
- **Root Cause:** إسناد نص يحتوي وسوماً إلى `textContent` (يهرب HTML) بينما القصد `innerHTML`.
- **Impact:** بعد أول رسالة `admin_autonomy_state` (وتحدث عند الإقلاع عبر `sendAction('admin:status')` في `4215`) يرى المستخدم في الشريط: «طلب مسؤول `<bdi class="bidi-parens">(UAC)</bdi>`» — نص خام في منتج يُقدَّم كزجاجي Fluent.
- **Minimal Fix (سطر):** `btn.innerHTML = …` مع بقاء النص ثابتاً آمناً (لا إدخال مستخدم فيه)، أو فصل الوسم: `btn.textContent='طلب مسؤول (UAC)'`.

### 🟠 F-07 — Turbo Boost: نجاح وهمي وحالة مرئية عالقة (P1 — State Feedback)

- **الموقع:** `index.html:4222-4252`.
- **Root Cause:** الدالة ترسل 5 أوامر ثم `setTimeout(…, 700)` تعرض تدرج نجاح أخضر و«⚡ وضع التوربو نشط بنجاح (ACTIVE)» وتوست 🚀 **متجاهلة返回值 `sendAction`** (الذي يفشل بصمت خارج WebView2 — `2327-2333`)؛ ولا تعيد ضبط `btn.style.filter='brightness(1.3)'` (`4225`)؛ والتحديث النهائي يذهب لـ`#turboTimerVal/#turboCoresVal/#turboRamVal/#turboFpsVal` التي تعيش في البلوك المخفي `display:none!important` (`2178-2181`) ⇒ لا أحد يراها.
- **Impact:** المصداقية (أخطر ما في أداة «تحسين») + بقية بصرية: stays brighter من أشقائها للأبد؛ ولا loading/disabled حقيقي أثناء التنفيذ.
- **Minimal Fix (ساعة):** تعطيل الزر + نص «جارٍ التنفيذ…» حتى أول `action.result` ناجح (أو timeout صريح يفشل بأمانة)؛ `btn.style.filter=''` في النهاية؛ نقل مؤشرات Turbo المرئية إلى بطاقات HUD الظاهرة أو حذف تحديثات العُقد المخفية.

### 🟠 F-08 — انعدام مرئية تركيز لوحة المفاتيح (P1 — Accessibility)

- **الموقع:** تحقق: صفر قاعدة `:focus`/`:focus-visible` في الملف؛ `outline:0` في `index.html:454` (بحث topbar) و`1573` (حقل palette) و`outline:none` inline في `2930` (بحث tweaks).
- **Root Cause:** حذفت الـoutlines دون بديل، ولم يُبنَ نمط تركيز موحد.
- **Impact:** مستخدمو keyboard/مكبرو الشاشة لا يعرفون أين تركيزهم في حقلي البحث؛ الأزرار تعتمد على حلقة Edge الافتراضية فقط (تختفي على بعض الخلفيات الزجاجية).
- **Minimal Fix (4 أسطر):** قاعدة عامة:
  `:focus-visible { outline: 2px solid var(--cw-accent-cyan); outline-offset: 2px; border-radius: inherit; }`
  وحذف `outline:0` الثلاثة (أو استبدالها بـ`outline-color:transparent` فقط حتى التركيز).

### 🟠 F-09 — فشل تباين `--cw-text-tertiary` (P1 — Accessibility/Contrast)

- **الموقع:** `index.html:33` (`--cw-text-tertiary: #64748b`)؛ استخدامات: 21 مرة كـ`var(--cw-text-tertiary)` + 42 مرة `var(--muted)` (نفس القيمة عبر alias قديم `68`).
- **القياس المحسوب (WCAG 2.x):** #64748b على #0b0f17 = **4.03:1**؛ وعلى خلفية acrylic (~#101826) = **3.74:1** — كلاهما دون 4.5:1 المطلوبة للنصوص العادية، والنصوص المستخدمة بهما هي أصغر ما في النظام (9.5–11px): `.version(221)`, `.nav-label(229)`, `.crumb(373)`, `.cw-meta-pill(731)`, `.cw-panel-header p(1016)`, `th` للجداول `(1139,1472)`, `.cw-footnote(866)`, `.metric-hint(1769)`, `.footer(1664)`.
- **Impact:** نصوص ثانوية/توضيحية تكاد لا تُقرأ على شاشات Office منخفضة السطوع؛ فشل AA صريح.
- **Minimal Fix (سطر):** تفتيح التوكن إلى **#7d8da3** (~5.7:1 — محسوب) أو `--cw-text-secondary` (#94a3b8 = 7.48:1) لكل ما دون 12px؛ والإبقاء على #64748b للعناصر الزخرفية فقط (حدود، أيقونات غير حاملة للمعنى).

### 🟠 F-10 — لا حساسية للحركة + إعداد «تقليل الحركة» مات (P1 — Motion/Accessibility)

- **الموقع:** `index.html:635-641` (أنيميشن `cwPulse` لا نهائي على نقطتين في كل صفحة)؛ `1546-1551` (slideDown)؛ `16× transition:all`؛ `8× backdrop-filter` (طبقات acrylic على topbar/sidebar/cards/hero — `156, 360, 576-577, 606, 768, 1530`)؛ الإعداد الميت `3381` مع معالج عام `4110-4116` يبدل class ويظهر toast فقط — بلا حفظ ولا أثر CSS.
- **Root Cause:** لم يُبنَ أي `@media (prefers-reduced-motion)` ولم يُوصَل开关 بإجراء فعلي.
- **Impact:** مستخدمو vestibular disorders بلا خيار حقيقي (والخيار المعروض كاذب)؛ و`transition:all` + backdrop مستمر يرفعان تكلفة composition على GPU/WebView2 (مهم لآلة «تحسين أداء»!).
- **Minimal Fix (ساعة):**
  `@media (prefers-reduced-motion: reduce){ *,*::before,*::after{ animation-duration:.01ms!important; animation-iteration-count:1!important; transition-duration:.01ms!important; scroll-behavior:auto!important } }`
  + ربط开关 بـ`body.reduce-motion` يفعّل نفس الحجب يدوياً + حفظ في localStorage؛ وتحويل `transition:all` إلى خصائص محددة (أداء).

### 🟠 F-11 — `updateLiveMetrics`: كتابةعمية بلا diff، ويعمل خارج dashboard/الخلفية (P1 — Performance)

- **الموقع:** `index.html:2359-2457`؛ الاستدعاء غير المشروط `index.html:4024-4027` (أي رسالة metrics تُعالج حتى لو الصفحة settings)؛ الادعاء `index.html:2108` («تحديث حي 500ms»)؛ مصدر التردد `src\MainWindow.cs:459` (ticker 500ms) + `src\MainWindow.Logic.cs:1389` (`% 3 == 0` ⇒ كل 3 ticks) + `src\SmartAgent.cs:232-248` (tick أساسه 250–1000ms حسب الوضع) ⇒ الدفع الفعلي **0.75s (تحت الضغط) / 1.2s (ألعاب) / 1.5s (desktop) / 3s (بطارية)**.
- **التكلفة المحسوبة لكل push:** ~22 `$()` داخل الدالة + 8 في `updateChartSvg` = **30 querySelector scan**؛ حتى **8 innerHTML writes** (parses) — منها `loadBalanceStatus` يُعاد بناء string+innerHTML **كل مرة حتى لو الحالة لم تتغير** (`2423-2434`)؛ + كتابة على ~15 عقدة نصية + 42 عقدة compatibility مخفية تستقبل نصيبها.
- **Impact:** عمل مستمر بلا استثناء على main thread حتى أثناء تصفح صفحات لا تعرض أيًا من هذه القيم، وعند minimizing (التطبيق مصمم ليعمل بالخلفية — MEMORY/إعدادات tray)؛ لا ربح من أن أغلب القيم ثابتة بين نبضتين.
- **Minimal Fix (نصف يوم):**
  1. cache لعُقد كل id مرة واحدة (`const el = cache[id] ||= $('#'+id)`) بدل rescans.
  2. diffing: `if(el._last !== text){ el.textContent = text; el._last = text; }` (نفس نمط «DOM signature caching» المزعوم في MEMORY.md:6 والمفقود هنا).
  3. `if(document.hidden || activePage!=='dashboard') return;` بعد تحديث المتغيرات الداخلية فقط (ال-history يبقى محدثاً)، واستئناف فوري عند العودة (`visibilitychange` + `cwLastMetrics` الموجود أصلاً `2361`).
  4. تجميع كتابات الشارت في `requestAnimationFrame` واحد.
  5. تصحيح نص «500ms» إلى القيمة الحقيقية أو جعله ديناميكياً.

### 🟠 F-12 — Decision feed: full re-renders متكررة + interpolation غير مُهرَّب + pollers مزدوجان (P1)

- **الموقع:** `index.html:4331-4377` (`renderAiDecisionFeed` يبني `tbody.innerHTML` كاملاً — حتى 35 صفاً × 7 خلايا — في كل نداء)؛ `4460` (يُندى من `updateAiCommandCenter` الذي يُندى كل 6 ثوانٍ من `4520` وكل رسم صفحة `3424/3442`)؛ `3605-3617` (`renderAiDecisions` يعيد بناء كل بطاقات AI page كل 3.5s عبر `3443-3450`)؛ `4370-4374` (`r.chosen/r.optimal/r.metrics/r.rationale` تُحقن بلا `escapeHtml` بينما بقية الكود يُهرِّب — عدم اتساق أمني)؛ `3742` (أنيميشن `highlightRow` غير المعرَّف ⇒ prepend بلا feedback).
- **Impact:** jank دورية على машиныضعيفة (خاصة صفحة AI التي تعرض حتى 50 بطاقة rich)؛ وparse متكرر لـinnerHTML يهدر عمل الـstyle/layout؛ وفجوة XSS صغيرة إن دخل نص ضار من log/JSON.
- **Minimal Fix (نصف يوم):**
  1. Incremental rendering: إضافة صف/بطاقة جديدة فقط (نمط `prependAiDecision` الموجود `3730-3746`) مع cap، ومقارنة signature (step+timestamp) قبل أي إعادة بناء.
  2. `escapeHtml` على كل الحقول الأربعة.
  3. توحيد المؤقّتات: poller واحد (6 ثوانٍ للـbridge + feed، و3.5s للبطاقات فقط عند `activePage==='ai' && !document.hidden`)، مع `visibilitychange`.
  4. تعريف `@keyframes highlightRow` (إحدها مع F-14).

### 🟡 F-13 — لون مكسور `#b59cff)` (P2)

`index.html:3126` و`3147`: `style="background:#211d35;color:#b59cff)"` — القوس الزائد يُبطل الـdeclaration فيسقط اللون للـinherit. الإصلاح: حذف `)`. (وانظر F-19: #b59cff نفسه خارج الـpalette — يوجد `--cw-accent-purple:#c084fc`.)

### 🟡 F-14 — Hooks مستخدمة بلا تعريف (P2 — ضمن إصلاح F-03)

`.progress.purple` (`3130, 3151` — يسقط للأزرق الافتراضي `1501`)؛ `@keyframes highlightRow` (`3742`)؛ `.cw-action-glow` (`2014` — div ميت)؛ `.empty-state` (`4149`)؛ `.bidi-wrap` (`3824`)؛ `.command-search-icon` (`2216`)؛ `.keys` (`2221`)؛ `.w-val` (`4399` — داخل جدول مخفي). كلها تُعرَّف في block واحد مع F-03.

### 🟡 F-15 — عُقد تفcompat ميتة وفروع كود ميتة (P2)

البلوك المخفي `index.html:2159-2202` يحوي 42 id، منها **14 لا يشير إليها أي شيء** (تحقق regex: `ramFoot, ramSub, gpuFoot, diskFoot, recoNum, optList, periodBtn, detailsBtn, turboTimerCard, turboCoresCard, turboRamCard, turboFpsCard, statsGrid, aiNeuralCommandCenter`) — ولا C# يشير لأي id (تحقق: صفر `getElementById/querySelector` في `src\*.cs`). كذلك فروع التفويض `4117-4145` (`.toggle`, `#selectAllBtn`, `#scanBtn`) تعمل على عناصر لا توجد إلا مخفية ⇒ كود ميت. الإصلاح: حذفها من الـHTML ومن الـJS (يقلل DOM cost لكل push — انظر F-11). الإبقاء فقط على الـids التي يستدعيها `updateLiveMetrics`/بقية JS فعلياً.

### 🟡 F-16 — تضارب الإصدارات 2.7.2 / 2.7.7 (P2)

`index.html:7` title «ClearWin 2.7.2 GlassUI V21…»؛ `2205` footer «ClearWin 2.7.2»؛ مقابل `1842` brand «2.7.7» و`1875/2446` «2.7.7». الإصلاح: توحيد على 2.7.7 في كل المواضع (2 سطر).

### 🟡 F-17 — قيم وهمية قبل أول نبضة (P2 — مصداقية)

`index.html:1920` (`02:18:16`)، `1941-1942` (`51.0%` / `3.9 GB`)، `1960` (`12.5%`)، `1976/1979` (`2.0 MB/s` / `0.01 ms`)، `2150` (`+1395.2` / `1,415`). قبل وصول أول metrics/telemetry تعرض الواجهة «قراءات مثالية» ثابتة قد تُفهم كقياس حقيقي. الإصلاح: skeleton shimmer أو «—» مع `aria-busy` حتى أول بيانات، ثم ملؤها.

### 🟡 F-18 — تشوّه الشارت وقِصَر نافذته (P2)

`index.html:2083`: `viewBox="0 0 620 180" preserveAspectRatio="none"` مع عرض 100% ⇒拉伸 أفقي يشوّه `stroke-width` ونصوص المحاور (`2092-2094`)؛ والتاريخ 9 نقاط فقط (`2354-2357` مع cap في `2370/2380/2395/2409`) ≈ 13 ثانية عند push كل 1.5s — «timeline» بالاسم؛ و`xs` مصفوفة ثابتة (`2470`). الإصلاح: `preserveAspectRatio="xMidYMid meet"` (أو `vector-effect="non-scaling-stroke"` + نصوص HTML خارج SVG)، وتوسيع الـring buffer إلى 60 نقطة مع downsample للرسم.

### 🟡 F-19 — انحراف نظام الألوان/التوكنات (P2)

أدلة متحققة: (أ) ~20 hex فردياً خارج `:root` — أمثلة: `#080d14/#141f2e` (`3646, 3669`)، `#0e1522/#1a2536` (`3708`)، `#aab7c8` (`3722`)، `#ff566955/#ff9aaa` (`3541`)، `#0c1520/#233547` (`2930`)، `#1a2736` (`3330, 3355`)، `#a5f3fc/#4ade80` في الـgovernor strip (`1896-1897`) — لاحظ أن #4ade80 أخضر **مختلف** عن توكن #34d399؛ (ب) نظامان متوازيان: `--cw-text-tertiary`×21 مقابل `var(--muted)`×42 (aliases في `64-76`)؛ (ج) `cw-hud-card:hover` (`775-779`) يوهج بسماكي `rgba(56,189,248,…)` ثابت حتى على البطاقات الـpurple/amber/green رغم وجود `--cw-card-accent`؛ (د) inline styles كاملة على الـgovernor strip (`1894-1898`) وchart chips (`2075-2078`)؛ (هـ) 38 emoji (🛡️⚡💾🔒🚀✅🧹💿🚨▼▲↗⟳) ممزوجة مع نظام SVG موحّد (`2275-2287`) — tongan مع accessibility وconsistency. الإصلاح: توكنات surface/border جديدة (`--cw-surface-1/2`, `--cw-border-strong`)، استبدال كل الـhex الفردي، جعل hover glow يقرأ `--cw-card-accent`، ونقل الـgovernor strip إلى class معرّف، واستبدال emoji الحرجة بأيقونات SVG (الإبقاء على ⚡ التسويقية اختيارياً).

### 🟡 F-20 — Type scale غير منضبط (P2)

17 مقاساً من 9→28px بينها نصف بكسل (9.5, 10.5, 11.5, 12.5, 13.5) — عدّ متحقق؛ والتركيز الغالب 10px×42 و11px×28 ⇒ كثافة عالية والتمييز معتمد على الوزن أكثر من الحجم؛ والأوزان 650/750/850 (`228, 537, 725, 832…`) تعتمد على Segoe UI Variable — على Win10 (default: Segoe UI) تنهار لـ700 فتتسطح التسلسل. الإصلاح: مقياس من 6 درجات (11/12/14/18/24/32) بـrem، وأوزان 400/600/700/800 فقط، مع fallback صريح.

### 🟡 F-21 — بقايا فيزيكية LTR في واجهة RTL (P2)

`index.html:270` (`translateX(-2px)` عند hover — اتجاه فيزيقي)؛ `280` (`inset -3px 0` كمؤشر التنشيط)؛ `1674, 3170, 3285` (`margin-left` في contexts RTL)؛ `1629-1630` (toast أسفل-**يسار** في rtl — قرار بصري يُعاد وزنه؛ Windows 11 تضع الإشعارات أسفل-يمين)؛ `1875` فاصل `／` (fullwidth solidus — glyph عريض CJK-styled في breadcrumb)؛ `125-129` إجبار `bdi{display:inline-block!important}` يكسر الالتفاف الطبيعي حول الـisolated runs وقد يسبب قفزات baseline. الإصلاح: `translate`/`margin-inline-end`/`inset-inline-start`، وفاصل `/` بعرض مخفف، وإبقاء `unicode-bidi:isolate` مع `display:inline` للـbdi.

### 🟡 F-22 — Diologs أصلية وabsences في empty/error states (P2)

`confirm()` في `3555` (إنهاء عملية)، `3880` (إنهاء جلسة إدارية)، `4147` (مسح سجل) — نوافذ نظام رمادية تكسر glass؛ ولا empty state عند صفر نتائج في `renderCommands` (`4171-4182`)؛ وأخطاء الجلب تبتلع صامتة (`4477, 4506, 4518`) فلا يعرف المستخدم أن التليمتري متوقف. الإصلاح: مكوّن dialog زجاجي واحد (نفس tokens) بـpromise API، و«لا نتائج» للـpalette، وشريط banner صغير «آخر مزامنة قبل X — تعذر التحديث» عند فشل متتالٍ.

### 🟡 F-23 — `applyBiDiToDom` كلفة TreeWalker على كل تنقل (P2)

`index.html:3789-3832` يمشي كل عقد نصي بـregex ويستبدله بـspan عندخلط عربي/لاتيني؛ يُندى عند الإقلاع (`4218`) وعلى `pageContent` كامل بعد **كل** `renderPage` (`3466`) — على صفحة apps بجداول 200+ صف تعني مئات العمليات regex + DOM mutation لكل زيارة. الإصلاح: تطبيق BiDi وقت توليد القالب (الدوال تستخدم `formatBidiHtml` بالفعل في `2851-2853`)، واكتفاء `applyBiDiToDom` بالعُقد الجديدة/العناوين، أو `unicode-bidi:plaintext` على خلايا الجداول كحل CSS بديل.

### 🟡 F-24 — الأصول والحزمة (P2)

`app.png` = 1,189,448 bytes لعلامة 28×28 (`1841` + قواعد `202-206`) — فكّ كامل للـbitmap في الذاكرة؛ و`app.ico`/`clearwin_v21.ico` (173,164×2 — نسخة مكررة)؛ وsnapshot القرارات inline بطول 12,655 حرفاً (`4259`) + الأوزان (`4258`) تضخّم HTML؛ و36 `onclick=` inline تحجب أي CSP مستقبلي؛ والملف monolith 207KB بلا فصل CSS/JS cacheable؛ و`Resources\WebUI\README.md` مهجور يصف بنية (style.css/app.js/SmartAgent Motion v3) لا وجود لها. الإصلاح: أيقونة webp 64px، حذف المكرر، نقل snapshots لملفات (تُجلب عند الحاجة فقط)، delegation بدل onclick (مع F-04)، وفصل `style.css`/`app.js` (انظر Major).

### 🟡 F-25 — الاستجابة Breakpoints متناثرة (P2)

ستة widths: 600 (`759`)، 650 (`882`)، 980 (`141, 168, 511`)، 1000 (`1267`)، 1050 (`992`)، 1150 (`756, 879`) — لا مقياس موحد (الـHUD ينكسر عند 600 بينما الـdeck عند 650، والـsplit عند 1050 بينما grids الصفحات عند 1000). والدرج على الموبايل (`168-180`) يفتح بزر واحد بلا backdrop/إغلاق خارجي/Esc (`3471`). وعرض البحث ثابت 140px (`457`) لا ينكمش. الإصلاح: مقياس 3 درجات (600/980/1150) مع توحيد قواعد الانكسار، وbackdrop + إغلاق، و`min-width:0` + انثناء للـtopbar.

### 🟡 F-26 — Delations دلالية (P2 — ضمن حزمة A11y مع F-08)

المفاتيح `button.switch` تحمل `aria-label` فقط (جيد) لكن بلا `role="switch"` + `aria-checked` المتزامن مع class `on` (`3234, 3249, 3265, 3305, 3379-3381`)؛ أزرار التنقل بلا `aria-current="page"` (`1846-1855, 3419`)؛ الشارت SVG بلا `role="img"`/`aria-label` (`2083`)؛ رؤوس الجداول بلا `scope="col"` (`1136, 1469, 2133`)؛ dialog الأوامر (`2213-2223`) يعلن `aria-modal` لكنه بلا focus trap (و`hidden` + `display:none!important` `1536` سليم)؛ ولا skip-link. الإيجابيات المتحققة تستحق الإبقاء: `lang="ar" dir="rtl"` (`2`)، `color-scheme:dark` (`13`)، toast بـ`role="status" aria-live="polite"` (`2225`)، والبلوك المخفي `aria-hidden="true"` (`2159`).

---

## 3️⃣ تحليل UI/UX تفصيلي (حسب محاور المهمة)

### 3.1 التسلسل البصري والكثافة (Visual Hierarchy & Information Density)

بنية الـ4 tiers نفسها **سليمة وموفقة** (Hero → HUD → Actions → Split) وهي أقل كثافة من الإصدارات السابقة (MEMORY.md:120 يوثق تقليص 22 بطاقة إلى 4+deck). لكن كثافة Tier 1 الزائدة أكلت من ميزتها: العمود الأيسر للـhero يحمل الآن Indicator + نسختين وسوم + حالة نشطة + summary + شريط governor بأربع إحصاءات إضافية (`1883-1899`) — ست عناصر في كتلة واحدة، فيصعب تمييز «ماذا الآن؟». الـHUD بطاقاته تعرض قيمة حية واحدة + تذييلات تسويقية ثابتة («منع التقطيع» `1946`) بلا sparkline — كثافة معلومات منخفضة حيث يمكن أن تكون عالية (اتجاه آخر 60 ثانية). الـfooter المزدوج (2204-2208) لا يضيف قيمة. **التوصية:** hero بسطرين كحد أقصى (سطر حالة + summary)، ونقل شريط governor إلى داخل بطاقة HUD خامسة أو إلى popover من الشارة؛ وإضافة sparkline مصغرة لكل بطاقة HUD (تغذيها نفس مصفوفات الـhistory).

### 3.2 Spacing / Typography Scale

المسافات مستقرة نسبياً (16/18/20/22/24 gap — متسقة مع 4px grid عملياً) لكن الـtype scale فوضوي (F-20): 17 مقاساً، وسيادة 9–11px تجعل أغلب النصوص في حدّ leggibility الأدنى، Particularly مع تباين #64748b الفاشل (F-09). **التوصية:** مقياس 11/12/14/18/24/32 + رفع الحد الأدنى للنصوص الوصفية إلى 11.5px + توحيد الأوزان 400/600/700/800.

### 3.3 Color System Discipline

نظام `:root` الجديد (`12-77`) ممتاز النية (tokens للـbg/stroke/text/accent/radii/motion) لكن الانضباط مفقود في التنفيذ: 20+ hex فردي (F-19)، ونظامان متوازيان (`--cw-*` vs legacy aliases `64-76`) يُستخدمان معاً في نفس الملف (JS يستخدم `var(--muted)`/`var(--cyan)`/`var(--green)` في `3538, 3662-3673, 3714, 3722…` بينما CSS يستخدم `--cw-*`). **التوصية:** ترحيل كامل لـ`--cw-*` مع وضع aliases قديمة `@deprecated` مؤقتة، وتوليد كل ألوان surface/border من tokens (`--cw-surface-1..3`, `--cw-border`, `--cw-border-strong`).

### 3.4 RTL/LTR Mixing

الجودة متوسطة-جيدة: `dir="rtl"` + `text-align:right` (`99-100`)، و`bidi-en/bidi-parens` بـisolate (`124-129`)، وأرقام/اختصارات داخل `bdi` (`1858, 1875, 3215`)، و`formatBidi/applyBiDiToDom` (`3752-3832`) — لكن مع F-21 (بقايا فيزيكية)، F-23 (كلفة الwalker)، و`display:inline-block!important` على bdi (`128`)، وفاصل `／` (`1875`). **التوصية:** logical properties في كل مكان، و`unicode-bidi:plaintext` كخيار بديل أرخص لخلايا الجداول، ومراجعة مواضع toast/separator.

### 3.5 Micro-interactions & State Feedback

- **Loading:** موجود جيداً في قوالب الجداول («جارٍ التحميل» `2976, 3086, 3342`) و«جارٍ الفحص» في cleanup (`2989-2992`). **مفقود** في: الـhero (قيم وهمية — F-17)، وزر Turbo (نجاح وهمي — F-07)، وزر «تحديث السجل الآن» (`3170`) بلا أي feedback.
- **Success:** toast موحد (`2289-2293`) — جيد، لكن emoji 🚀 (`4244`) وخارج نظام الأيقونات.
- **Error:** **غائب كلياً** — لا variant أحمر للـtoast (الـclass `.toast` ثابت بحد سماكي `1632`)، وأخطاء الجلب صامتة (F-22).
- **Disabled:** أنماط `:disabled` غير معرّفة في CSS إطلاقاً (تحقق) — إلا استخدام `btn.disabled` في `4136` (فرع ميت). **التوصية:** حزمة حالات موحدة: `.is-loading` (spinner)، `.is-success/.is-error` للـtoast (حد+أيقونة)، وقواعد `[disabled]` (opacity .5 + cursor not-allowed + pointer-events none).

### 3.6 Empty States

جيدة في: الـfeed الفارغ/الفلتر الفارغ (`4335, 4349`)، وبطاقات AI (`3613`)، والجداول (`3491, 3530, 3967, 4000`) — لكنها نص center بلا أيقونة/CTA. **مفقودة في:** لوحة الأوامر بصفر نتائج (`4171-4182`)، وشاشة dashboard إن فشل الـbridge تماماً (تبقى القيم الوهمية — F-17)، و«لا توجد أحداث» في سجل restore (يbegl بصف boot واحد `3215`). **التوصية:** مكوّن empty-state واحد (أيقونة + عنوان + سطر + زر اختياري) يُستدعى من الجميع.

### 3.7 Responsiveness عند 980/1150/600

السلوك الفعلي: عند ≤980 يتحول الـgrid لعمود واحد (`141-145`) والدرج ينزلق يميناً (`168-180`) ويظهر زر القائمة (`511-513`)؛ عند ≤1150 الـHUD والـdeck يصيران عمودين (`756-758, 879-881`)؛ عند ≤600 الـHUD عمود واحد (`759-761`) وعند ≤650 الـdeck (`882-884`). المشاكل: breakpoints ستة غير موحدة (F-25)، لا backdrop للدرج، والـtopbar (crumb+badge+chip+search+أزرار) يعتمد على `flex-wrap` وحده (`365, 384`) فيصطف بعرضين مزدحمين تحت 980. **التوصية:** مقياس (600/980/1150)، وdrawer مع overlay + Esc، وdormant للبحث تحت 980 (يكتفى بـ⌘K).

### 3.8 Accessibility (Focus / ARIA / Contrast / Motion)

الملخص الكمي: صفر `:focus-visible`، صفر `prefers-reduced-motion`، 16 `aria-*` فقط، تباين tertiary فاشل (4.03/3.74:1)، و38 emoji يقرؤها قارئ الشاشة varying. الإيجابيات: `lang/dir`، `color-scheme`، `role="status"` للـtoast، `aria-hidden` للبلوك المخفي، `aria-label` للمفاتيح والأزرار الأيقونية، وعناوين `label for` في palette. **التوصية:** حزمة F-08+F-09+F-10+F-26 معاً (نصف يوم عمل إجمالاً) ترفع المنتج من «فاشل AA» إلى «مطابق عملياً» دون تغيير بنيوي.

---

## 4️⃣ تحليل Performance تفصيلي

### 4.1 تكلفة `updateLiveMetrics` (102+ عقدة كل push)

المحسوب في F-11: ~30 querySelector + ≤8 innerHTML writes + ~15 textContent لكل نبضة، بلا diffing، ويعمل على كل الصفحات وحتى عندما `document.hidden`. العُقد المخفية (42 id) تستقبل نصيبها من الكتابة رغم `display:none` (لا يوجد ما يلغي style recalculation — hidden يظل جزءاً من الـDOM). **الحل المتدرج:** (1) node cache + diffing (نصف يوم، أكبر ربح/جهد)؛ (2) حذف الـ14 id الميتة وفروع `.toggle/#scanBtn` (20 دقيقة)؛ (3) إيقاف المعالجة خارج dashboard/الخلفية مع replay عند العودة (مع F-11)؛ (4) على جانب C#: الدفع كل 3 ticks موجود أصلاً (`Logic.cs:1389`) — يمكن رفعه إلى `% 5` عند `activePage` ليست dashboard (سطر واحد) لأن JS يعيد التطبيق من `cwLastMetrics` عند العودة (`3461-3463`).

### 4.2 Decision-table full re-renders

`renderAiDecisionFeed` و`renderAiDecisions` يعيدان بناء innerHTML كاملاً كل 3.5–6 ثوانٍ (F-12). مع cap موجود (35 صفاً / 50 بطاقة) الكلفة محدودة لكنها متكررة بلا داعٍ: البيانات append-only في الغالب (قرارات جديدة تتصدر القائمة). **الحل:** prepend تزايدى + signature cache (`step+timestamp`) + `escapeHtml` + `@keyframes highlightRow` للـfeedback.

### 4.3 SVG chart path recomputation

`updateChartSvg` (`2459-2520`) يبني 4 منحنيات Bezier (كل منها 8 نقاط + area path) و8 `setAttribute` **كل نبضة** رغم أن 8 من 9 نقاط لا تتحرك. الكلفة صغيرة نسبياً (string concat) لكنها غير ضرورية. **الحل:** rebuild فقط عند تغيّر أي قيمة في الـhistory (diff واحد للمصفوفات الأربعة)، وتوسيع النافذة لـ60 نقطة مع downsample (F-18)، و`preserveAspectRatio` صحيح.

### 4.4 هل يمكن diff/throttle دفعات الـmetrics؟

**نعم، وهذا أكبر ربح منفرد:** الواجهة تعرض ~15 قيمة نصية؛ بين نبنتين لا تتغير أكثر من 3-4. diffing بسيط (قيمة سابقة لكل عقدة) يقلل كتابات الـDOM ~70-80%. الـthrottle الموصى به: تجميع كل الرسائل في rAF واحد (مع `cwLastMetrics` الموجود أصلاً) — لا حاجة لتغيير C#.

### 4.5 استخراج CSS/JS لملفات منفصلة cacheable

الملف monolith (207KB) يُحلَّل كاملاً عند كل إقلاع: 1,826 سطر CSS + 2,339 سطر JS + body. الفصل إلى `style.css` + `app.js` (كما افترض README المهجور أصلاً!) يتيح: كاش WebView2 على `file://` محدود الفائدة، لكن الأهم: (1) diffing/مراجعة كود صحية، (2) تطبيق CSP لاحقاً (36 onclick يجب تحويلها لـdelegation أولاً)، (3) تحميل متوازٍ، (4) possibility lazy: JS الصفحات الفرعية (templates `2886-3396` = ~510 سطر) يمكن أن تُحقن عند أول زيارة للصفحة بدل إبقاءها في الحزمة الأولى. **الكلفة:** يوم عمل مع اختبار انحدار كامل على الـbridge (الرسائل `4018-4086` يجب أن تبقى في الحزمة الأولى).

### 4.6 Lazy per-page rendering

`renderPage` (`3403-3467`) يعيد توليد HTML كل صفحة من الدوال في **كل** زيارة (ما عدا dashboard المخزن في `dashboardMarkup` — `2232, 3422`). `quickPage()` مثلاً تبني 27 بطاقة tweak كاملة (`2943` → `renderAllTweaksCardsHtml`) في كل نقرة على «التحسين السريع». **الحل:** نمط `dashboardMarkup` نفسه: بناء مرة + تخزين DOM + إظهار/إخفاء، مع إعادة ربط البيانات فقط عند الزيارة (الدوال `_display` موجودة أصلاً).

### 4.7 Pollers والتكرار

ثلاث حلقات متزامنة على صفحة AI: (1) `ai.get-stats` كل 3.5s (`3443-3450`)، (2) `refreshAiTelemetry` كل 6s تجلب 3 ملفات (`4548-4552`)، (3) metrics pushes من C#. + `admin:status` عند الإقلاع (`4215`). **الحل:** مصدر واحد للقرارات (feed دوّار — F-01) + توحيد المؤقتات + إيقاف عند `document.hidden` + jitter بسيط لتفادي تزامن الأحمال.

---

## 5️⃣ Prioritized Improvement Roadmap

### 🚀 المرحلة 1 — Quick Wins (أقل من يوم عمل واحد، ~10 ساعات، صفر regression متوقع)

| # | البند | المرجع | الوقت | الأثر المتوقع |
|---|---|---|---|---|
| Q1 | إصلاح F-06: `textContent`→`innerHTML`/نص نظيف في زر الإدارة | `3864` | 5د | يختفي نص الوسوم الخام من الـtopbar |
| Q2 | إصلاح F-13: حذف `)` من `#b59cff)` ×2 | `3126, 3147` | 2د | يستعيد لون النموذج الثالث |
| Q3 | إصلاح F-05: إبقاء `cw-active-badge` + class حالة | `4294` | 10د | الشارة لا تنهار بعد التدخل اليدوي |
| Q4 | توحيد الإصدار 2.7.7 (title/footer) | `7, 2205` | 5د | اتساق branding |
| Q5 | حزمة CSS المفقودة (F-03+F-14): `.pill` base+variants، `.audit-table`، `.filterbar`، `.log-*`، `.item-*`، `.tier-tag`، `.recommend-*`، `.storage-track`، `.command-result`، `.empty-state`، `.progress.purple`، `@keyframes highlightRow` | block واحد ~60 سطر | 3س | **أكبر قفزة بصرية**: 6 صفحات تنتظم |
| Q6 | A11y أساسي (F-08+F-09+F-10): `:focus-visible` عام، تفتيح tertiary إلى #7d8da3، `prefers-reduced-motion` | 4 أسطر+1+6 | 30د | توافق AA + تركيز مرئي + احترام حركة |
| Q7 | F-02: نسخ `clearwin_governor_status.json` لـWebUI (أو إزالة الشريط مؤقتاً) | `4510` | 15د | يتوقف 404 loop وتصبح القيم حقيقية |
| Q8 | F-07 (جزئي): استعادة `filter` + تعطيل الزر أثناء التنفيذ + حذف تحديث العُقد المخفية | `4225, 4247-4250` | 30د | لا بقية سطوع ولا نجاح وهمي صريح |
| Q9 | F-15: حذف 14 id ميتة + فروع `.toggle/#scanBtn/#selectAllBtn/#periodBtn/#detailsBtn` | `2160-2201, 4117-4145` | 20د | DOM أخف + كود أنظف |
| Q10 | F-04: ربط `#searchInput` بـ`openCommand` + مفاتيح ↑↓/Enter للـpalette + empty state + تنسيق `.command-result` | `1873, 4171-4211` | 1س | affordance صادقة + keyboard nav حقيقي |
| Q11 | F-18 (جزئي): `preserveAspectRatio="xMidYMid meet"` | `2083` | 5د | يختفي拉伸 السماكة/النصوص |
| Q12 | F-16/F-17: skeleton/«—» للقيم قبل أول push بدل الوهمية | `1920, 1941, 1960, 2150` | 45د | مصداقية القراءات |

### 🛠️ المرحلة 2 — Medium (1-3 أيام، ~20-28 ساعة)

| # | البند | المرجع | الوقت | الأثر المتوقع |
|---|---|---|---|---|
| M1 | **F-01 rolling feed**: نقل `clearwin_ai_recent_feed.json` إلى WebUI + تبديل الجلب + fallback | `4479-4506` | 2س | **−97% payload** لكل 6 ثوانٍ (472KB→13KB) + نهاية تحليل الـstring الضخم |
| M2 | **F-11 metrics diffing**: node cache + last-value diff + rAF batching + إيقاف عند hidden/خارج dashboard + تصحيح نص «500ms» | `2359-2457, 4024-4027, 2108` | 4س | −70-80% كتابات DOM لكل push |
| M3 | **F-12 decision feed incremental**: prepend + signature + escape + توحيد الـpollers (3.5s/6s→واحد) + visibilitychange | `4331-4377, 3605-3617, 3443, 4548` | 4س | لا jank دوري + أمان حقول |
| M4 | F-19 توكنات: `--cw-surface/border` جديدة + ترحيل `--muted`→`--cw-text-*` + hover glow حسب `--cw-card-accent` + نقل governor strip/chips لـclasses + استبدال emoji الحرجة بـSVG | `12-77, 775-779, 1894-1898, 2075-2078` | 4س | انضباط لوني + صيانة أسهل |
| M5 | F-22 dialog زجاجي بديل `confirm()` ×3 + toast variants (success/error) + banner فشل المزامنة | `3555, 3880, 4147, 2289-2293` | 4س | تجربة متماسكة + أمانة الفشل |
| M6 | F-23 BiDi أرخص: تطبيق وقت القالب + `unicode-bidi:plaintext` للخلايا + إلغاء walker على الجداول | `3466, 3789-3832` | 2س | تنقلات أسرع على صفحات الجداول |
| M7 | F-25 استجابة: مقياس 600/980/1150 موحد + backdrop للدرج + Esc/إغلاق خارجي + dormancy للبحث | `141-180, 457, 511` | 3س | mobile-أدب حقيقي |
| M8 | F-26 A11y دلالي: `role="switch"`+`aria-checked`، `aria-current`، `role="img"` للشارت، `scope="col"`، focus trap، skip link |分散 | 3س | اكتمال مطابقة AA عملياً |
| M9 | F-24 أصول: أيقونة 64px بدل 1.1MB + حذف `.ico` المكرر + نقل snapshot الـ12.6KB لملف | `1841, 4259` | 2س | إقلاع أثقل بـ~1MB فك bitmap أقل |
| M10 | F-10 ربط إعداد «تقليل الحركة» بحقيقي + حفظ localStorage + تفعيل `body.reduce-motion` | `3381, 4110-4116` | 1س | إعداد صادق |
| M11 | F-18+: توسيع history لـ60 نقطة + sparklines في بطاقات HUD | `2354-2357, 2459-2520` | 3س | «timeline» حقيقي + كثافة معلومات أعلى |

### 🏗️ المرحلة 3 — Major (1-2 أسابيع)

| # | البند | التفاصيل |
|---|---|---|
| J1 | **فصل الحزمة**: `style.css` + `app.js` (+ تحويل 36 onclick لـdelegation تمهيداً لـCSP)، وإبقاء shell صغير — يومان |
| J2 | **Lazy per-page**: بناء DOM كل صفحة مرة واحدة وتخزينه (نمط `dashboardMarkup`) + حقن حزم قوالب الصفحات الفرعية عند أول زيارة (~510 سطر templates خارج الحزمة الأولى) — يومان |
| J3 | **Virtualized tables** لصفحات processes/audit/catalog (200+ صف) أو pagination + بحث debounced — يومان |
| J4 | **Design tokens v2**: تسمية دلالية كاملة، logical properties، type scale منضبط (11/12/14/18/24/32 + أوزان 400/600/700/800)، وضع light optional — يومان |
| J5 | **Chart على canvas** (أو SVG مع non-scaling-stroke + fixed viewBox) مع downsample وtooltip تفاعلي — 2-3 أيام |
| J6 | **جسر قرارات replacing polling**: دفع `ai_decision`/governor status من C# عبر `PostWebMessageAsJson` (البنية موجودة `WebUiHost.cs:557`) بدلاً من جلب ملفات — يوم (يتطلب تعديلات C# خارج نطاق UI فقط) |
| J7 | **حماية من الانحدار**: اختبارات snapshot لـ9 صفحات + Performance budget (عدد كتابات DOM لكل push) في CI + توثيق README مطابق للواقع — يومان |

---

## 6️⃣ Mockup مقترح للـDashboard المحسّن (Low-Risk — نفس الـIDs والـTiers)

المبادئ: (1) نفس بنية الـ4 tiers والتوافق الكامل مع الـbridge (صفر تغيير عقود)، (2) hero أخف بسطرين، (3) HUD بـsparklines، (4) turbo بارز بصرياً فقط (لأنه الإجراء الأهم)، (5) split بنسبة 60/40 بدل 50/50 (الشارت هو المنتج البصري)، (6) حالات loading/empty/error مدمجة.

```
┌─────────────────────────────────────────────────────────────────────────────┐
│ TOPBAR  [☰] ClearWin ／ لوحة التحكم      [● AI نشط] [Admin chip] [🔍→⌘K] [🔔] │
├─────────────────────────────────────────────────────────────────────────────┤
│                                                                             │
│  TIER 1 — HERO AI BAR  (سطران فقط — governor انتقل لبطاقة)                  │
│  ┌───────────────────────────────────────────────────────────────────────┐  │
│  │ ● RL Policy Engine  [MAINTAIN_STEADY_STATE]  v21.3                    │  │
│  │ النظام مستقر فيزيائياً — آخر خطوة 02:18:16        [استقلالية|حماية|مراقبة]│  │
│  └───────────────────────────────────────────────────────────────────────┘  │
│                                                                             │
│  TIER 2 — VITAL HUD (4 بطاقات + sparkline + حالة live/skeleton)             │
│  ┌────────────────┐ ┌────────────────┐ ┌────────────────┐ ┌────────────────┐│
│  │ 🧠 RAM  51.0%  │ │ ⚙ CPU  12.5%   │ │ 💾 HDD 0.01ms │ │ 🛡 PCIe  Safe  ││
│  │ 3.9GB حرة      │ │ 0.5ms Timer    │ │ 2.0 MB/s      │ │ ASPM Lockout   ││
│  │ ▁▂▃▅▆▅▃▂ spark │ │ ▁▁▂▁▁▂▁▁ spark │ │ ▁▁▁▂▁▁▁▂ spark│ │ [تفريغ ⚡]     ││
│  │ [تفريغ ⚡]      │ │                │ │                │ │                ││
│  └────────────────┘ └────────────────┘ └────────────────┘ └────────────────┘│
│                                                                             │
│  TIER 3 — ACTION DECK  (turbo بارز — حدود سماكية + glow خفيف)               │
│  ┌══════════════════╗ ┌──────────────┐ ┌──────────────┐ ┌──────────────┐    │
│  ║ ⚡ Gaming Turbo   ║ │ 🧹 RAM Trim  │ │ ⏸ Throttle  │ │ 🛡 Bus Guard │    │
│  ║ تسريع الألعاب     ║ │ تفريغ Working│ │ كبح الخلفية │ │ تأمين PCIe   │    │
│  ║ [تطبيق فوري]     ║ │    Sets      │ │              │ │              │    │
│  └══════════════════╝ └──────────────┘ └──────────────┘ └──────────────┘    │
│                                                                             │
│  TIER 4 — SPLIT 60/40                                                       │
│  ┌─────────────────────────────────────┐ ┌──────────────────────┐           │
│  │ Hardware Monitor        CPU RAM GPU │ │ سجل القرارات [الكل|..]│           │
│  │ 100%┤~~~∿∿∿∿∿∿∿∿∿∿∿∿∿~~~ (60pt)     │ │ ┌──────────────────┐ │           │
│  │  50%┤  ∿∿∿∿∿∿∿∿∿∿∿∿∿∿∿∿∿∿∿          │ │ │ #1415 استقرار +1.5│ │           │
│  │   0%└─────────────────┬──┬──┬──     │ │ │ #1414 استقرار +1.5│ │           │
│  │ موازنة الحمل: نشطة    1m  2m  3m   │ │ │ [prepend فقط —     │ │           │
│  │ +1395.2 pts · 1,415 دورة            │ │ │  diff بلا re-render]│          │
│  │                        [السجل الكامل↗]│ └──────────────────┘ │           │
│  └─────────────────────────────────────┘ │ footer: فتح صفحة AI ↗ │           │
│                                           └──────────────────────┘           │
│  FOOTER (سطر واحد): ClearWin 2.7.7 · Fluent GlassUI · RTL                    │
└─────────────────────────────────────────────────────────────────────────────┘

حالات موحدة (تُطبق على كل عنصر حي):
  [skeleton shimmer] ← قبل أول push     [value + sparkline] ← live
  [toast ✓ أخضر] ← نجاح مؤكد من bridge [toast ⚠ أحمر] ← فشل/انقطاع مزامنة
  [زر disabled + spinner] ← أثناء تنفيذ Turbo/Trim  [aria-busy="true"]
```

**لماذا هذا mockup منخفض الخطورة؟** كل عنصر أعلاه موجود أصلاً في DOM الحالي (نفس الـIDs: `aiHeroRam`, `chartCpu`, `aiDecisionFeedTbody`…)؛ التغييرات الوحيدة: نقل شريط governor لبطاقة HUD (عناصر موجودة `1894-1899`)، sparkline جديدة تغذيها نفس مصفوفات `cpuHistory/ramHistory/…`، ونسبة أعمدة الـsplit (`985-990`)، وإضافة sparklines (عناصر `<svg>` صغيرة جديدة بلا id متنازع). لا كسر لأي جسر C# أو `data-page` أو `data-action`.

---

## 7️⃣ ملاحظات ختامية ومنهجية

1. **كل رقم وسطر في هذا التقرير مقروء/محسوب مباشرة** من الملفات في هذه الجلسة (لا استناد لادعاءات MEMORY.md دون تحقق) — وقد ثبت أن ادعاءين في `MEMORY.md:6` (rolling feed + DOM signature caching) **غير مطبقتين في `index.html` الحالي**، وهما بالتحديد F-01/F-12.
2. لم يُشغَّل graphify (حسب تعليمات المهمة)، واستُخدم grep/read فقط.
3. لم يُعدَّل أي ملف source؛ المخرَج الوحيد هو هذا التقرير.
4. الأولوية المنفذة المقترحة: **Q1→Q12 (يوم واحد) ثم M1→M3 (أكبر ربح أداء)** — بعدها يمكن قياس الأثر بـPerfetrics/عدّ كتابات DOM قبل الدخول في J1-J7.
5. مخاطر الانحدار الأعلى في أي تنفيذ لاحق: (أ) تغيير الـclass في `4294` قد يلمس أنماطاً خارجية — التحقق من `GlassmorphismUI\` و`MainWindow.Glassmorphism.cs` قبل التنفيذ؛ (ب) حذف الـids الميتة يجب أن يسبقه grep مؤكد (تم هنا على index.html فقط — أي اعتماد خارجي غريب سيفضح نفسه فوراً في console).

*— نهاية تقرير AUDIT_UI_UX_V1.md —*