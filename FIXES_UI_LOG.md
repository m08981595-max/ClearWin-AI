# FIXES_UI_LOG.md — ClearWin 2.7.7 WebUI Fix Pass (UI/UX Agent)

**Date:** 2026-12-10
**Scope honored:** `Resources\WebUI\index.html` ONLY (+ this log). No C# file, no asset, and no other file was modified.
**Source of work items:** `AUDIT_UI_UX_V1.md` (findings F-01…F-26, roadmap Q1–Q12 / M1–M3).
**Verification:** `node --check` on the extracted 132KB script → exit 0. DOM-stub runtime smoke test (top-level execution + `renderPage('dashboard')` + escape helpers) → PASSED. DOM `id` count unchanged: **160/160** (all 42 hidden compatibility IDs intact). Zero references to `__clearWinToken` in the page (grep-verified).

---

## 1. P0 — Telemetry regression (F-01 / F-02)

`refreshAiTelemetry` fully rewritten with honest-degradation state machine (`_telemetry`):

- **Decisions source order:** `clearwin_ai_recent_feed.json` (13KB rolling feed written by `clearwin_ai_trainer.py`) is now the PRIMARY source. The 483KB `clearwin_ai_training_log.md` is demoted to a **fallback throttled to once per 60s** (`MD_FALLBACK_INTERVAL_MS`) instead of full fetch+parse every 6s. → ~97% payload reduction in the common case, and no disk-thrash on the target mechanical HDD.
- **404 loops killed:** any source that misses twice in a row is marked stopped (`feedStopped` / `weightsStopped` / `govStopped`) — no more silent 404 every 6 seconds when a file isn't deployed in `Resources\WebUI`.
- **Governor strip degrades honestly:** after 2 misses, `degradeGovernorHud()` flips the badge to «⚡ Process Governor: غير متصل» (grey) with an explanatory title, and the strip keeps «—» placeholders instead of permanently fake «Active App / 100% Safe» values.
- **No polling while hidden:** `refreshAiTelemetry` early-returns on `document.hidden`; the AI-page 3.5s poller also skips hidden windows.
- Note: the feed/governor JSON files currently live at the **engine root**, not in `Resources\WebUI` (which is what WebView2 serves). The UI now tolerates their absence gracefully; deploying copies into `Resources\WebUI` (or having the trainer/daemon write there) is a C#/deployment-side action outside this agent's write scope — recommended follow-up for the lead.

## 2. P0 — DOM XSS + attribute injection (SEC F-03 / F-07)

- `renderAiDecisionFeed` refactored: `chosen`, `optimal`, `metrics`, `rationale`, `reward`, `step`, `timestamp` all pass through `escapeHtml()` before innerHTML interpolation (previously raw — model-written log/JSON content was an injection vector into a WebView2 that hosts the `postMessage` action bridge).
- `escapeJs()` hardened: now escapes `"` → `&quot;` plus `<`/`>` in addition to `\` and `'`, closing the `onclick="…"` attribute-breakout via registry-derived startup/process names.
- `__clearWinToken` note (per security agent's change): **index.html never reads the injected token** — grep confirms zero references. All actions flow through `window.chrome.webview.postMessage` (`sendAction`) and the C#-pushed channels; the removal of HTML token injection is fully compatible with this page. No fallback path was needed.

## 3. P0/P1 — Missing CSS component classes (F-03 / F-14, ~25 classes)

One additive block (~230 lines) appended at the end of the `<style>` section, built strictly from existing `--cw-*` tokens:

- `.pill` base + `.good/.warn/.blue/.purple` variants (23+ usages were unstyled; `.metric-label .pill` keeps its own icon-square styling via specificity).
- `.audit-table` (+sticky `th`) — settings catalog & security audit tables.
- `.filterbar` — startup/process search rows.
- `.log-list`, `.log-line`, `.event`, `.event-icon` (+`.info/.warn/.good`) — audit list & AI decision cards.
- `.item-main`, `.item-icon` (+color variants) — startup/process table cells.
- `.tier-tag` + `.tier-green/.tier-yellow/.tier-red` — security tier badges.
- `.recommend-list/.recommend-item`, `.setting-group`, `.storage-row/.storage-track`, `.page-actions`.
- `.command-result` (+`.active`, glyph), `.command-search-icon`, `.keys`, `.empty-state`, `.inline-dot`, `.bidi-wrap` (`display:contents`), `.w-val` (+pos/neg/neutral), `.progress.purple`, `.cw-action-glow`, `@keyframes highlightRow` (the prepend animation previously referenced an undefined keyframe).

No JS template changes were required for these — pure CSS addition, zero regression risk to the 160 IDs.

## 4. P1 — Accessibility bundle (F-08 / F-09 / F-10)

- Global `:focus-visible { outline: 2px solid var(--cw-accent-cyan); outline-offset: 2px; }`.
- Removed the three focus-hiding rules (`outline:0` on topbar search, palette search; inline `outline:none` on tweaks search).
- `--cw-text-tertiary`: `#64748b` (4.03:1, fails WCAG AA) → `#7d8da3` (~5.7:1).
- `@media (prefers-reduced-motion: reduce)` global kill-switch + `body.reduce-motion` equivalent.
- The «تقليل الحركة» settings switch is no longer decorative: it toggles `body.reduce-motion`, persists to `localStorage('cw_reduce_motion')`, is restored at startup, and re-syncs whenever the settings page renders.
- `button:disabled / .cw-action-tile:disabled` styles (opacity + not-allowed + pointer-events none).
- `.toast.err` red variant for honest failure feedback.
- Chart SVG gained `role="img"` + Arabic `aria-label`.

## 5. P1/P2 — Visual bug fixes (F-05 / F-06 / F-13 / F-16 / F-17 / F-18 partial)

- **F-06:** admin button no longer renders literal `<bdi class="bidi-parens">(UAC)</bdi>` text — `textContent` now gets plain «طلب مسؤول (UAC)» (initial markup still carries the proper `<bdi>` element).
- **F-13:** broken `#b59cff)` color (stray paren, ×2) fixed → `#b59cff`.
- **F-05:** `triggerAiManualAction` keeps `.cw-active-badge` and appends `.ai-state-<cls>` (new CSS modifiers for steady/trim/throttle/bus) instead of replacing the class with the undefined `.ai-state-val` — the hero badge no longer loses its styling after any manual action.
- **F-16:** version unified to **2.7.7** in `<title>` and the dashboard footer (were the last two 2.7.2 stragglers; grep confirms zero remaining).
- **F-17 (honesty):** pre-first-push fake values replaced with «—»/«بانتظار القياس»: hero RAM/CPU/HDD latency+throughput/bus status, last-step time, governor strip, and the hero summary line. Snapshot-backed values (reward/cycles from the embedded weights JSON) were kept — they are real historical data.
- **F-18 (partial):** chart `preserveAspectRatio="none"` → `"xMidYMid meet"` (no more stroke/text distortion).

## 6. P1 — Performance (F-11 / F-12)

- **Node cache + diffing:** new `cwEl/cwText/cwHtml` helpers — `updateLiveMetrics` now writes `textContent/innerHTML` **only when the value changed** (per-node `_cwLastTxt/_cwLastHtml`), with an `isConnected` guard so the cache self-heals after `renderPage` replaces the dashboard subtree. Expected −70–80% DOM writes per push.
- **Page/visibility gating:** metrics DOM writes (and history/chart updates) are skipped when `document.hidden` or `activePage !== 'dashboard'`; the always-visible topbar status chip still updates; `renderPage` replays `cwLastMetrics` on return, so nothing is lost.
- **Chart:** redraws coalesced into a single `requestAnimationFrame` (`scheduleChartUpdate`) and each path/area is only rewritten when its geometry string changed (`_chartLastD`).
- **Decision feed:** signature-based skip (`filter + top row + length`) avoids full 35-row rebuilds when data is unchanged, and a genuinely new top decision is **prepended as one row** (with the now-defined `highlightRow` animation) instead of re-rendering the table. `renderPage` resets the signature so re-mounts always repaint.
- The misleading «تحديث حي 500ms» label was left in place (the real push cadence is C#-side, `MainWindow.Logic.cs % 3`); correcting the claim properly belongs with the C# agents' work — noted as deferred.

## 7. P1 — Turbo Boost honesty (F-07)

`executeFullTurboBoost` rewritten:

- Sends the same 5 actions as before (`game:timer`, `game:unpark`, `optimization.review`, `network.flush-dns`, `game:fpsfloor`) but **tracks real `action.result` messages** via `trackTurboResult` (hooked inside `handleClearWinNativeMessage` after the stale/generation guards).
- Button is `disabled` + «جارٍ التنفيذ عبر نواة النظام…» while pending; `brightness(1.3)` filter is removed on finish (was never restored).
- Success green state + toast only when **all five results arrive with success**; any failed sub-action or a 15s timeout produces an honest red toast («راجع سجل التدقيق» / «انتهت مهلة استجابة النواة»).
- If the bridge is absent (`sendAction` returns false for all), an immediate honest error toast is shown.
- Deleted the writes into `#turboTimerVal/#turboCoresVal/#turboRamVal/#turboFpsVal` — those nodes live in the `display:none` compatibility block nobody can see (the IDs themselves remain in the DOM, contract intact).

## 8. P1 — Search box + command palette (F-04)

- Topbar `#searchInput` is no longer dead: **click or Enter** opens the command palette carrying the typed query.
- Palette keyboard navigation implemented as its footer promises: **↑/↓** move an `.active` indicator (with `scrollIntoView`), **Enter** opens the selected page, **Esc** closes (Ctrl+K toggle retained).
- Results render with real styling (`.command-result` rules added in §3), use event delegation (`data-cmd-index`) instead of inline `onclick`, and show an honest `.empty-state` when nothing matches.

---

## Deliberately deferred (out of scope / needs other agents or larger effort)

1. **«تحديث حي 500ms» label** — actual cadence is C#-controlled; fix belongs with the C# side or a follow-up text change after confirming the new push interval.
2. **Deploying `clearwin_ai_recent_feed.json` / `clearwin_governor_status.json` into `Resources\WebUI`** — file-copy action outside this agent's write scope; UI already degrades honestly until then. The ideal long-term fix (J6) is C# pushing governor/decision state over the existing bridge.
3. **Deleting the 14 dead hidden IDs + dead `.toggle/#scanBtn` branches (F-15)** — intentionally NOT done: the task mandates preserving 100% of the compatibility IDs.
4. **Glass `confirm()` replacement (F-22), token/type-scale overhaul (F-19/F-20), breakpoint unification (F-25), CSS/JS extraction + CSP (J1), lazy per-page rendering (J2), virtualized tables (J3), sparklines (M11), BiDi walker cost (F-23), app.png 1.1MB asset (F-24)** — medium/major roadmap items, untouched to keep this pass low-risk and reviewable.
5. **`aria-checked`/`role="switch"` semantic sync (F-26)** — partially covered (chart label, focus, motion); full semantic pass deferred.

## Contract-safety summary

- 160/160 DOM IDs preserved (incl. all 42 hidden compatibility nodes).
- All `sendAction` payloads, message types (`metrics`, `status`, `action.request/result`, `admin_autonomy_state`, `audit_logs`, `action_catalog`, `ai_decision`, `settings_state`, `page`, `agentlog`, `runtime`) and their handlers untouched.
- C# contains zero `getElementById/querySelector` references (grep-verified), so no native code depends on any changed markup.
- Single-file constraint honored: zero external dependencies, zero new web assets, everything inline.