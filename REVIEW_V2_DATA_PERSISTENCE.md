# مراجعة سلامة البيانات والحفظ — النسخة الثانية (مضغوطة)

> أُعدّت بواسطة الـ lead مباشرة بعد توقف وكيل المراجعة (rev-data attempt ×2).
> أدلة grep/قراءة على الكود ما بعد الإصلاح + ملاحظة حية من تشغيل التدريب الفعلي (20:25).

## 1. خريطة artefacts الحفظ (%LOCALAPPDATA%\ClearWin\agent\)

| الملف | الكاتب | الصيغة | Checksum | التعافي من التلف |
|-------|--------|--------|----------|------------------|
| ml_nn_v2.dat (+ .bak1-3) | SmartAgent.MLModel.cs | binary ensemble weights | ✅ ml_nn_v2.dat.sha | ✅ فشل checksum → backup (OptAI Fault Tolerance test يغطيها) |
| rl2.dat (+ .bak1-3) | SmartAgent.RL2.cs:631 SaveRL2Data | نصي #V1\|updates\|count + صفوف state\|action\|qa\|qb\|tgt\|vis | ❌ **لا checksum** | ⚠️ parsing متسامح: أسطر تالفة تُتجاوز (RL2.cs:677 continue) لكن لا كشف تلف صامت |
| experiences.dat / learning.dat / profiles.dat / rules.dat / stats.dat / usage.dat / advanced_features.dat | SmartAgent.cs AtomicWrite (:7086) + SetStateQValue | نصي/ثنائي مع تدوير bak1-3 | ❌ بلا checksum | ⚠️ مثل rl2.dat |
| ai_memory.dat | AiPersistentMemory.cs | — | ❌ | ⚠️ |
| journal.dat (registry backup) | SetRegistryValueWithBackup | .ini journal | ❌ | ✅ إعادة التشغيل يستعيد (RestoreAllBackedUpRegistrySettings في MainWindow ctor) |
| clearwin.log / audit / ai_decisions | CWLog.cs:381, ClearWinAuditLogger.cs:135, AiDecisionLogger.cs:154 | AppendAllText | n/a (logs) | ⚠️ append غير ذري — تقاطع قارئ/كاتب نادر |

## 2. الذرية (Atomicity)

- ✅ `AtomicWrite` (SmartAgent.cs:7086) مستخدم لمسارات البيانات الرئيسية (rules.dat:5715, experiences.dat:7125, rl2.dat:656) — نمط temp+replace صحيح.
- ⚠️ كتابات مباشرة غير ذرية على مسارات حية: `MainWindow.WebUi.cs:1203` (WriteAllBytes لتصدير ai_memory JSON — مسار export، خطورة منخفضة)، `MainWindow.Logic.cs:1686`، `MainWindow.Settings.cs:627` (إعدادات — يُنصح بتوحيدها عبر AtomicWrite)، `DevWhitelist.cs:40,182`.
- ⚠️ سجلات AppendAllText (CWLog/AuditLogger/AiDecisionLogger): مقبولة للسجلات لكن قارئ dashboard قد يرى سطراً نصف مكتوب أثناء الكتابة — الأثر تجميلي.

## 3. نوافذ فقدان البيانات

- الحفظ debounce (SAVE_DEBOUNCE_MS=2000) + حفظ دوري كل ~45ث (مُلاحظ حياً: rl2.dat.bak1-3 تدور كل 45 ثانية) → فقدان أقصى ~45ث من الخبرة عند crash قاسٍ — مقبول ومعزول بتدوير bak×3.
- ✅ الإغلاق seguro: Closed handler يستدعي Stop() → SaveData + RestoreAllBackedUpRegistrySettings + EmergencyStopAllOptimizations.
- ⚠️ **ملاحظة تشغيلية حقيقية من اليوم:** أُنهيت العملية الحية بـ Stop-Process (الإغلاق اللطيف لم يكتمل في 15ث) — لم تُفقد بيانات لأن آخر حفظ كان قبل ~30ث ولأن journal/states تُستعاد عند الإقلاع. هذا ي证实 أن مسار الإغلاق يستحق مراجعة (ربط مع REVIEW_V2_STABILITY F6).

## 4. مخاطر Security-adjacent

1. **rl2.dat بلا توقيع/checksum** — ملف معدّل يدوياً يمكنه تسميم قرارات RL2 (حقن Q-values عالية لإجراء خطير). الإصلاح: إضافة rl2.dat.sha بنفس نمط ml_nn_v2.dat (خطوة صغيرة عالية القيمة).
2. **ProcessWhitelist.json قابل للكتابة من المستخدم** (موثق في AUDIT_SECURITY F-12) — استثناءات قتل يمكن التلاعب بها.
3. ResolveLoadPath/journal paths — لا path traversal مُصادف عليه (الكل تحت _dataDir ثابت)، لكن التحقق من الأسطر يجب أن يرفض مفاتيح خارج النطاق.
4. test-simulated registry backend (SimulatedRegistryValues) معزول بـ ResetRegistryBackupStateForTests — لا تسريب للإنتاج مُلاحظ.

## 5. أثر إصلاحات الجولة على الحفظ (تحقق حي)

- ✅ **F7 (سقوف RL2) مثبت إنتاجياً:** بعد deep-training، rl2.dat انكمش من 845,306 → 509,482 bytes — الجدول الآن bounded عند RL2_MAX_STATES=400 والـ eviction يحذف صفوف Union الأربعة معاً.
- ✅ SaveRL2Data لا ينفجر مع 400 حالة (فُحص أثناء التدريب — 0 استثناءات في stderr).
- ⚠️ لكن: الانكماش يعني أن الحالات القديمة الأبرد حُذفت من الحفظ — سلوك مقصود (eviction) لكنه يعني أن "الذاكرة طويلة الأمد" لـ RL2 bounded بحكمة؛ موثق كمقبول تصميمياً.

## 6. قائمة الإصلاحات المقترحة (مرتبة)

1. **P1:** إضافة checksum (rl2.dat.sha + experiences.dat.sha) والتحقق عنده Load مع fallback للـ .bak.
2. **P2:** توحيد كتابات Settings/export عبر AtomicWrite.
3. **P2:** حماية ProcessWhitelist.json (توقيع hash أو نقله لمجلد مقيد ACL).
4. **P3:** سطور سجلات append-only مع فواصل escrita ذرية (write-temp+move للسجل النشط عند الإقلاع).