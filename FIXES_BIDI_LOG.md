# FIXES_BIDI_LOG.md — ClearWin 2.7.7 WebUI Arabic/English Direction Fix

**Date:** 2026-12-10 17:55 (Africa/Cairo)
**Directive:** "عيزك ظبط التطبيق هنا عشان بيدخل العربي في الانجليزي و الاتجاه" (Eng. Abdullah Mohamed).
**Scope:** `Resources\WebUI\index.html` ONLY (+ this log + MEMORY.md entry). No C# file touched. All edits tagged `FIXES-BIDI`.
**Deployment:** fixed file copied to the live install `C:\Users\<user>\AppData\Local\ClearWin\Resources\WebUI\index.html` (and the nested `WebUI\WebUI\` copy). Previous live file backed up as `index.html.bak_20261210_175518`. App restarted; log confirms "ClearWin Light WebView2 Glass UI loaded successfully as primary interface".

---

## Bugs found (reproduced with a Node harness against the real strings)

1. **HTML-entity mangling (the main "العربي بيدخل في الإنجليزي" corruption).**
   `applyBiDiToDom` ran `formatBidi(escapeHtml(nodeValue))`, and the old word regex
   matched *inside* entities: `&gt;` → `&<bdi class="bidi-en">gt</bdi>;`, same for
   `&amp;` / `&quot;` / `&lt;`. The browser then rendered a literal `&`, an isolated
   `gt`, and `;` as separate direction runs, flipping their order inside Arabic
   sentences (e.g. "حرارة المعالج >= 95°C" and any log/message containing `<`, `>`, `&`, `"`).

2. **Pure-LTR strings were shredded.** Strings with no Arabic at all (English tweak
   titles/descriptions from `meta.json`, `D:\OLLAMA\MODELS` paths, `RAM: 71.0% (Free:
   2329.9MB) | CPU: 61.3%` metrics, `clear -> Trim` arrows) were chopped into island
   fragments by the word regex, even though the browser's native bidi algorithm lays
   those out correctly on their own. Backslashes/colons were not in the word class, so
   paths split into `D` / `:` / `OLLAMA` / `\` fragments with RTL-resolved neutrals
   between them — visibly scrambled direction.

3. **`display: inline-block !important` on `bdi, .bidi-en, .bidi-parens`.** Every
   isolated English run became an unbreakable block: long English descriptions could
   not wrap inside narrow cards (overflow) and baselines/line-breaking shifted.

4. **Walker re-processing loop.** `applyBiDiToDom` compares `formatted !== n.nodeValue`
   (formatted+escaped vs raw) — always true for text containing `& < > "` — and the
   skip list did not include `.bidi-wrap`, so every `renderPage` pass re-wrapped
   already-processed nodes into fresh nested spans (DOM bloat, progressive slowdown).

## Fixes applied

1. **`formatBidi` rewritten** as a single entity-aware pass:
   - returns the input untouched when it contains **no Arabic** (native bidi handles
     pure-LTR/digit runs correctly) or **no Latin** (pure Arabic needs no isolation);
   - HTML entities (`&name;`, `&#num;`, `&#xhex;`) are atomic tokens — never split;
   - an LTR run = word of `[A-Za-z0-9]` + internal technical punctuation `_.\/+%#:~'`
     and backslash (paths/versions/units stay whole), optionally several space-separated
     words ("Standby List", "RAM: 71.0%", "Process Governor");
   - bracketed groups without Arabic ("(Cleanmgr)", "[HVCI]") are isolated together
     with their brackets as `.bidi-parens`;
   - trailing sentence punctuation `.,:;!?` is peeled out of the island so it resolves
     in the Arabic (paragraph) context instead of being glued to the English run;
   - digits-only runs are left native.
2. **CSS:** removed `display: inline-block !important` from the BiDi helper rule
   (kept `direction: ltr` + `unicode-bidi: isolate`, which is all isolation needs;
   `bdi` is inline by default). The unrelated SVG-icon `inline-block` rule was left
   untouched.
3. **`applyBiDiToDom`:** added `.bidi-wrap` to the `closest()` skip list (no re-wrap
   nesting) and changed the change-detection to compare against `escapeHtml(nodeValue)`
   (no pointless span churn for entity-containing text).
4. **Contract safety:** `formatBidiHtml` signature/behavior for mixed strings preserved;
   all existing static `<bdi class="bidi-en">` / `<bdi class="bidi-parens">` markup in
   the page still matches the CSS selectors; no DOM ids, no postMessage payloads, no
   C# bridge code touched.

## Verification

- `node --check` on the extracted inline script → exit 0.
- 18-case Node harness over real app strings (tweak titles/descriptions, governor
  strip, decision-feed metrics/rationale, entities, paths, arrows, brackets, pure
  Arabic, pure English) → **ALL PASSED**: zero `&<bdi` entity mangling, balanced
  `<bdi>` tags, pure-LTR/pure-Arabic strings pass through byte-identical.
- Headless Edge `--dump-dom` of the fixed page → 0 entity-mangle patterns, 14
  `.bidi-wrap` spans (no nesting growth), page renders normally.
- Live app restarted on the deployed file and came up clean (see Deployment above).

## Notes / follow-ups

- `git` and `graphify` CLIs are not installed on this machine, so the AGENTS.md
  incremental-commit and `graphify update` steps could not be executed here; the
  change is fully contained in `Resources\WebUI\index.html` and is revertible via
  the `.bak_20261210_175518` backup or by re-applying the reverse of the tagged edits.
- The same old buggy `formatBidi` still exists in the stale duplicates
  (`ClearWin-AI-Repo\Resources\WebUI\index.html` and
  `clearwin_v19_scrollbar_control\Resources\WebUI\index.html`); they were intentionally
  left untouched (non-destructive protocol — the `_ClearWin_Engine` tree is the live one).