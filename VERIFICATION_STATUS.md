# ClearWin AI v2.7.7 — Verification Status

**Last updated:** 2026-11-25 (Africa/Cairo)
**Scope:** `ClearWin_AI_v2.7.7_Repaired/clearwin_v19_scrollbar_control`
**Authority:** This file is the current status record. It supersedes older "final", "100%", and "independent verification" claims in README, MEMORY, CHANGELOG and historical reports.

> **Evidence policy.** Every statement below is tagged with how it was obtained:
> `SOURCE-CONFIRMED` (read from code/config), `MEASURED` (command executed in this review), or `UNVERIFIED` (not re-run here).
> **No independent verification was performed in this review.** A Release build was executed on 2026-11-25 and is recorded below; no installer run, runtime test, performance benchmark or visual UI check was executed. Nothing in this file should be cited as a third-party audit.

---

## 1. Architecture — Hybrid SmartAgent: INTEGRATED (`SOURCE-CONFIRMED`)

The Hybrid SmartAgent architecture is present in source and committed at `ecfef03`:

- **Design ratio:** **80% hardcoded rules + 20% frozen causal-neural inference** for Game Boost.
  - `src/SmartAgent.HybridAI.cs` defines `HYBRID_RULE_SHARE_PERCENT = 80`, `HYBRID_NEURAL_SHARE_PERCENT = 20`, `HYBRID_MIN_TRUST_FOR_NEURAL = 0.80`, `ResidualScale = 0.2`.
  - `ExecuteGameBoost()` runs phase 1 (deterministic service stops / known hog kills) then phase 2 (frozen NN may only touch unknown third-party processes, capped at 20% of the candidate pool / max 3 kills).
  - `LoadAndAuditWeights()` audits weight integrity and exposes `Trust`; `SetInferenceMode(bool)` freezes inference; `HybridAuditReport` records the result.
  - UI status string in `src/MainWindow.HybridAI.cs`: "قواعد ثابتة 80% + استدلال عصبي مجمد 20%".
  - Execution facade: `src/SmartAgentService.cs` → `RunGameBoostAsync()`, `RestoreDefaultAI()`, `EndGameBoost()`.
  - Baseline weights: `Resources/AI/ai_baseline.json` (committed).
- **Caveat:** the 80/20 split is a **design constant for the Game Boost path**, not a measured share of all agent decisions. No runtime benchmark of that ratio was performed (`UNVERIFIED`).

---

## 2. UI — WPF-UI (Mica) IMPLEMENTED, BUT NOT YET LINKED (`SOURCE-CONFIRMED`)

- Native WPF-UI 4.0.3 Mica backdrop is implemented in `src/MainWindow.NativeUI.cs` via DWM / `WindowBackdropType.Mica`.
- XAML views and ViewModels are present and committed: `Views/AiSettingsPage.xaml(.cs)`, `Views/GameBoostPage.xaml(.cs)`, `Views/SettingsPage.xaml(.cs)`, `src/ViewModels/GameBoostViewModel.cs`, plus `src/MainWindow.HybridAI.cs` code-behind.
- **Build system (updated 2026-11-25, after this report was committed):** an SDK-style `ClearWin.csproj` now exists at `_ClearWin_Engine/ClearWin.csproj` with `net472`, `UseWPF=true`, `Views\**\*.xaml` Page items, WPF-UI 4.0.3 and WebView2 1.0.4191.47. The three Views XAML files now carry `x:Class`, and `src/MainWindow.NativeUI.cs` instantiates compiled pages instead of using `XamlReader.Load`.
- **Build verification (`MEASURED`, 2026-11-25):** .NET SDK **8.0.428** was installed with winget. `dotnet build ClearWin.csproj -c Release` **succeeded** (exit 0; first run 1m00s with 1 warning, then **0 errors / 0 warnings** after removing the unused `_cachedGlassShadow` field; incremental rebuild 12s). Output: `bin/Release/net472/ClearWin.exe` (1,804,800 bytes). The WPF markup compiler generated `Views/{GameBoostPage,AiSettingsPage,SettingsPage}.baml` plus matching `.g.cs` files containing `InitializeComponent()`, confirming the XAML views are now compiled (BAML) instead of parsed at runtime. `build.ps1` remains only as a legacy fallback.

---

## 3. Security — SIGNATURES PRESENT BUT NOT TRUSTED (`MEASURED`, 2026-12-09)

**The earlier "MAIN BINARIES AND SETUP SIGNED / Valid" claim in this section no longer holds and has been removed.** Re-measured on 2026-12-09:

| File | Authenticode status |
|---|---|
| `_ClearWin_Engine/release/v2.7.7/ClearWin-Setup-2.7.7.exe` | **`UnknownError`** — signed by `CN=ClearWin Technologies` with a DigiCert timestamp, but "A certificate chain processed, but terminated in a root certificate which is not trusted by the trust provider" |
| `_ClearWin_Engine/release/v2.7.7/ClearWin-WebInstaller.exe` | **`NotSigned`** |
| `bin/Release/net472/ClearWin.exe`, `ClearWin.AdminHelper.exe` | not re-checked in this pass |

The signing certificate (`DF4A1FD31F8ECC91E237492EBBBF45DAC675DAA6`, valid 2026-11-25 → 2027-11-25) is **not present in any trust store on this machine**: not `CurrentUser\Root`, not `CurrentUser\My`, not `LocalMachine\Root`. The 2026-11-25 measurement recorded it as added to `CurrentUser\Root`; that entry is gone.

**Impact:** on a clean machine the binaries are untrusted and SmartScreen/Defender will warn. This is not a regression in the signing — a self-signed root never transferred trust to another machine in the first place. **Distribution requires a CA-issued code-signing certificate.** Full detail and the threat model are in `SECURITY.md`; artifact hashes are in `release/SHA256SUMS.txt`.

Positive controls that **do** exist in code (`SOURCE-CONFIRMED`, not a substitute for signing): ephemeral 32-byte bridge token with Origin/Referer checks in `LocalWebBridge.cs`, web-action allowlist in `WebUiHost.cs`, and AdminHelper named-pipe parent-PID authentication in `AdminHelperProgram.cs`. Known gaps: the token is injected into the served HTML, its comparison is not constant-time, and `/api/metrics` is served without a token.

**Locked tweaks (`MEASURED`, 2026-12-09):** all four still exit 3 with `BLOCKED (NOT TESTED)` when `CLEARWIN_ALLOW_DEFERRED_VM_TWEAKS` is unset. They were hardened in this pass to refuse to apply when `TweakBackupEngine.ps1` is missing, and their `undo.ps1` fallbacks — which previously re-ran the apply command, set a different BCD value than the original, or ran a destructive `netsh int tcp reset` — now refuse instead.

**Developer Whitelist (`MEASURED`, 2026-11-25):** `src/DevWhitelist.cs` is compiled into both `ClearWin.exe` and `ClearWin.Background.dll`. `ProcessWhitelist.json` is created once (writable app folder, otherwise `%LOCALAPPDATA%\ClearWin`) with 6 default names: `WorkBuddyAI`, `opencode-cli`, `Code`, `devenv`, `AgentHost`, `ClearWin`. `TryKill()` in `SmartAgent.HybridAI.cs` now bypasses any whitelisted process and writes `Bypassed [Name] - Whitelisted` to `agenthost.log`; verified by probe (`WorkBuddyAI=True`, `opencode-cli=True`, `notepad=False`, bypass line present). The TrayHost "Developer Whitelist" toggle now calls `DevWhitelist.SetEnabled()` and persists to the JSON file; the file is not re-read on every tick.

---

## 4. Testing and validation — 173/173 PASSED (`MEASURED`, 2026-12-09)

- **Test registration:** `src/TestEntry.cs` contains **173 `Run("...")` registrations** (137 `Test...Public` methods in `UnitTests.cs`, 32 in `OptimizationAITest.cs`). Counted from source (`SOURCE-CONFIRMED`).
- **Execution (`MEASURED`, 2026-12-09):** `dotnet build ClearWin.sln -c Release` → **0 warnings, 0 errors** across all 5 projects. `bin/tests/Release/ClearWinTests.exe` → **173 passed, 0 failed, 173 total, 93855 ms, exit code 0**. Raw output: `reports/TEST_BASELINE_2026-12-09.log`.
- This is the first actual run recorded in this repository. Every earlier "173/173" claim in README, MEMORY and CHANGELOG was unbacked; the numbers 127 / 158 / 171 in older documents refer to other points in time and are not comparable.
- **Build fix required to reach this result:** `ClearWin.Tests.csproj` did not define `DEBUG`, so `CWLog`'s de-dup accounting hooks (guarded by `#if DEBUG`) were absent and the test project failed with 10 x `CS0117`. `DEBUG` is now defined **for the test project only**; `ClearWin.exe` still ships without the hooks.
- **Isolation:** the run wrote to a `%TEMP%\ClearWinTests\<pid>` sandbox via `TestSandbox.DataRoot`, with `SmartAgent.DisableRealExecution = true` and `CLEARWIN_TEST_REG_PREFIX=SOFTWARE\ClearWin\TestSandbox`. No live system state was touched.
- **Tweaks:** 27 tweak folders exist. **4 of 27 require VM validation** before production use and remain locked as `NOT TESTED`:
  `disable-dynamic-ticking`, `disable-hpet`, `optimize-network-settings`, `set-services-to-manual`.
- **Model:** fresh installs require injection of a pre-trained **`ml_nn_v2.dat`**. That file is **absent from the repository** (`SOURCE-CONFIRMED` by full-tree search). `Resources/AI/ai_baseline.json` is the hybrid weight baseline, **not** a trained `ml_nn_v2.dat`; without the trained checkpoint, cold-start neural behaviour is not production-validated.

---

## 5. Source control state (`MEASURED`)

- Git repository root: `_ClearWin_Engine` (the project root is **not** a Git repository).
- Local commits made in this session: `ecfef03` (Hybrid AI source secured), `f042537` (fake verification claims purged), `5a1dbfe` (SDK-style csproj + compiled XAML). **No push was performed.** Remote: `https://github.com/m08981595-max/ClearWin-AI.git`.
- The `CS0169` fix in `src/ClearWin.Controls.cs` and the updated signature status below are staged for the next cumulative commit in this cleanup sequence.
- The fake independent-verification document `_ClearWin_Engine/reports/ClearWin_AI_v2.7.7_Independent_Verification_Report.md` has been **deleted** (deletion staged in Git). Its original text was never a separate audit: it was a byte-identical copy of the internal engineering audit, later rewritten only to confess that fact. No unique evidence was lost.
- Duplicate audit resolved: `_ClearWin_Engine/reports/ClearWin_AI_v2.7.7_Engineering_Audit_Report.md` was byte-identical to `_ClearWin_Engine/ENGINEERING_AUDIT_REPORT_AR.md` and has been deleted; the root AR file is canonical (it is linked from README and product-readiness-report). `FINAL_PRODUCTION_LAUNCH_REPORT.md` has been rewritten: the fake quad-agent sign-offs, certificate codes and "100% independent" claims were removed and replaced with factual internal-review statements.

---

## 6. Priority actions before release

| # | Action | Why |
|---|---|---|
| P1 | Decide whether to retire `build.ps1` | SDK build is green with zero warnings |
| P1 | Sign the root web bootstrapper and replace the local self-signed root with a CA-issued certificate for distribution | Current trust is local-only; bootstrapper is still unsigned |
| P1 | Add AdminHelper as a second SDK project instead of copying the legacy binary | **Done** — `src/AdminHelper/ClearWin.AdminHelper.csproj` now builds the real source (OutputPath fixed to `..\..\bin\Release\net472\`); the earlier wrong path silently packaged the legacy binary |
| P1 | Restore ClearWin UI from the system tray / a second launch | **Done (`MEASURED`)** — startup with `--tray` now creates the HWND before hiding and waits for a named restore event; second launch at 18:30 produced `Restore event received`, `Window restored from tray/second launch`, and a visible window (`HWND=1311608`, `MainWindowTitle=ClearWin`) |
| P1 | Minimize-to-tray must always leave a tray icon | **Done (`MEASURED`)** — tray icon is now created even in SafeStartup; full context-menu reflection bug fixed; `Tray icon initialized with full context menu`, `Window minimized to tray (icon=True)` measured |
| P1 | AI decision log must not contain fabricated entries | **Done (`MEASURED`)** — removed `SeedBaselineRecords()` file writes and test-generated records; every new record carries `source` (`live`/`simulated`), legacy lines load as `legacy-unverified` and show a UI badge; measured `BootPerformanceBurst durationMs=938 source=live`, 4/4 new lines tagged; build 0 warnings/errors |
| P1 | Power-plan decisions must not claim a game exit when none occurred | **Done (`MEASURED`)** — `RestoreBalancedOrPreviousPowerPlan(previousPlanGuid, fromGameExit=false)` now logs a neutral reason by default; genuine game-exit callers pass the flag. Measured after reinstall: `SwitchPowerPlan dur=796 src=live reason=استعادة خطة الطاقة المعتادة بعد انتهاء نافذة الأداء العالي` |
| P1 | Wire `AgentHost` to the registered AdminHelper pipe | **Done — both server and client measured.** Handshake/ping `Connected`; `process.kill` end-to-end through the pipe with kill success, `PROTECTED_PROCESS` (lsass), `SELF_KILL_BLOCKED`, `INVALID_PID`, `PROCESS_NOT_FOUND` all measured. Client path measured via `AdminHelperClient` probe: `ENABLED=True`, sync `Killed`, async victim dead, both `agenthost.log` lines written. Elevated *target* kill not directly measured (would need one admin-shell test); the Helper itself is confirmed high-IL |
| P0 | Inject a trained `ml_nn_v2.dat` into fresh install packages | Cold-start neural behaviour is unvalidated |
| P1 | Re-run `build-tests.ps1` and record the actual pass/fail count | No current test evidence |
| P1 | VM-validate the 4 locked tweaks | 4/27 tweaks are still unverified |
| P1 | Resolve duplicate audit reports and stale version strings (2.6 / 2.7.2 / 2.7.4) | Credibility and traceability |

---

*This is an honest status report, not a certificate of correctness. Claims not marked `MEASURED` or `SOURCE-CONFIRMED` must not be presented as verified.*

## 8. Closed loop — fixes applied and measured (2026-12-09)

Each item went through change → test → fix → result.

### 8.1 Why the app never ran with administrator rights (`MEASURED`)
Root cause, read from the log and the build output:
1. `bin/Debug/net472/ClearWin.AdminHelper.exe` did not exist. `AdminSessionManager.ResolveHelper` returned null, so no process was started at all: `ClearWin.AdminHelper.exe not found in application path`.
2. `src/AdminHelper/ClearWin.AdminHelper.csproj` wrote its output to a fixed `bin\Release\net472` path, and `ClearWin.csproj` did not build it. A Debug build therefore could never produce the helper.
3. The helper's `app.manifest` (`requireAdministrator`) was never embedded, because the project did not set `ApplicationManifest`. The shipped helper carried the default `asInvoker` level.
4. `src/app.manifest` for the main app is `asInvoker` by design: the app elevates through the helper (`Verb="runas"`), not as a whole.

Fixes:
- Helper `OutputPath` is now `..\..\bin\$(Configuration)\net472\`.
- `ClearWin.csproj` has a `ProjectReference` to the helper (no assembly reference), so every build produces the helper next to `ClearWin.exe`.
- Helper csproj sets `<ApplicationManifest>app.manifest</ApplicationManifest>`.

Result: `ClearWin.AdminHelper.exe` (27,648 bytes) is present in `bin/Debug/net472`, and its embedded manifest reports `requireAdministrator`. The next admin action raises one UAC prompt. The UAC consent itself was not clicked, so the elevated session is not yet proven end to end.

### 8.2 Restore point on an unelevated background path (`SOURCE-CONFIRMED`)
`SystemRestoreHelper.TryCreateRestorePoint` used to skip with `process is not elevated`. It now falls back to the helper action `system.create_restore_point` when `AdminSessionManager.IsAdminConnected` is true.

### 8.3 Tweak script syntax (`MEASURED`)
`powershell.exe -File tweak_syntax.ps1 Resources\tweaks`: `checked=79 with_errors=1` before, `checked=79 with_errors=0` after.
The failing script was `ultimate-performance-plan/apply.ps1`: it held Arabic text in UTF-8 without a BOM, so PowerShell 5.1 read it as ANSI and rejected line 13. The file was re-saved as UTF-8 with BOM.

### 8.4 Test suite (`MEASURED`)
`ClearWin.Tests.csproj` → `bin/tests/Debug/ClearWinTests.exe`: **173 passed, 0 failed, 173 total** (101.5 s), full run, empty sandbox per process.
Fixes needed for a stable full run:
- `TestAIEvaluationLabPublic` now calls `SetInferenceMode(false)`; training under the frozen shipping default learned nothing (40% accuracy).
- `TestAI: Prior Knowledge Pretraining` now uses `new SmartAgent(false)`; in a full run the sandbox already held a trained model, so `ModelNeedsPrior()` was false and no Q-state was seeded.

### 8.5 Runtime check (`MEASURED`)
App rebuilt and restarted; log shows 0 `[ERROR]` lines after the restart and `HybridAI: Audit: COMPLETE MATCH | trust 1.000 | mapping OK`.
Open issue: `TickUI: OnTick elapsed=194-457ms` is still logged. The UI thread cost is not fixed.

## 9. Admin session and TickUI cost (`MEASURED`, 2026-12-09)

### 9.1 One admin action executed, session started
`ClearWin.exe --admin-self-test` requests one elevated session 8 s after start (new diagnostic flag in `Program.cs`). The user approved the Windows UAC prompt.
Log:
```
09:44:02.354 AdminSessionManager: Elevation requested. helper=...\bin\Debug\net472\ClearWin.AdminHelper.exe
09:44:07.289 AdminSessionManager: Admin session connected. helper pid=6484
09:44:07.297 Program: Admin self-test result: elevated=True connected=True
```
Audit entry: `admin.session_started | AdminHelper | SUCCESS | VERIFIED` in `%LOCALAPPDATA%\ClearWin\audit\`.
`ClearWin.AdminHelper.exe` ran as PID 6484. The request took about 5 s, which is the time the user needed to answer UAC.

New log lines in `AdminSessionManager.RequestAdminElevationAsync` make the path visible: request, helper path, user cancel, connected.

### 9.2 TickUI cost: 194-457 ms to 56 ms median
Measurements use the new `CLEARWIN_TICK_PERF=1` flag, which logs every tick instead of every fifth tick. Same machine, app minimized, 45-80 samples.
| | min | p50 | p90 | p95 | max |
|---|---|---|---|---|---|
| before | 172 | 194 | 451 | 545 | 735 |
| after | 3 | 56 | 226 | 263 | 347 |

Phase timing showed two fixed costs and several avoidable redraws. The changes:
1. Thermal and GPU temperature counters: one PDH read costs about 35 ms each. They now run every 10 ticks (20 s), and a failed sensor probe waits 30 ticks before it retries. Before this the probe retried on every tick.
2. `NetworkInterface.GetAllNetworkInterfaces()` + `GetIPv4Statistics()` cost about 40 ms. They now run every 4 ticks (8 s).
3. GPU 3D engine counters cost about 57 ms per read. They now run every 4 ticks (8 s). `CheckAIProcesses` moved from 5 to 10 ticks.
4. The WebUI metric push cost 40-60 ms. It now runs every 3 ticks (6 s).
5. `CircularProgress.SetProgress` built a new `LinearGradientBrush` and a new `PathGeometry` on every tick for 8 rings. The brush is now cached and frozen, and a change under 0.5% is skipped. Rings redraw every 2 ticks and the monitor graphs every 2 ticks.
6. CPU frequency registry read moved from every tick to every 30 ticks.
7. `DashboardView` phase marks stay in the code. With `CLEARWIN_TICK_PERF=1` they log the full per-tick breakdown; without it, only a phase of 100 ms or more is logged.

What is left: a stall of 220-350 ms remains every 10-15 s. The phase log shows two sections slow in the same tick (for example s2=230 and s3=192 in one tick) with zero garbage collections. That points to a WPF layout or render pass, not to the code of one section. It is not fixed.
