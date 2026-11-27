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

## 3. Security — MAIN BINARIES AND SETUP SIGNED (`MEASURED`)

The self-signed certificate `CN=ClearWin Technologies` (thumbprint `DF4A1FD31F8ECC91E237492EBBBF45DAC675DAA6`, valid to 2027-11-25) was added to **CurrentUser\Root** on this machine. `Get-AuthenticodeSignature` then returned:

| File | Status |
|---|---|
| `_ClearWin_Engine/bin/Release/net472/ClearWin.exe` | **Valid** — `Signature verified.` Signer `CN=ClearWin Technologies`, DigiCert timestamp |
| `_ClearWin_Engine/bin/Release/net472/ClearWin.AdminHelper.exe` | **Valid** — `Signature verified.` Same signer and timestamp |
| `_ClearWin_Engine/release/v2.7.7/ClearWin-Setup-2.7.7.exe` | **Valid** — `Signature verified.` Same signer and DigiCert timestamp; rebuilt from the SDK Release output |
| `_ClearWin_Engine/ClearWin-Setup.exe` (web bootstrapper) | **NotSigned** |

**Impact and limits:** local SmartScreen/UAC trust warnings are bypassed **on this machine only**, because the self-signed root is in the current user's Trusted Root store. This does **not** transfer to other machines: a CA-issued certificate is still required for distribution. `installer.iss` now packages `Wpf.Ui.dll` / `Wpf.Ui.Abstractions.dll` (fixing the 20:48 Mica startup regression), `AgentHost.exe`, `ClearWin.Background.dll` and `register-helper-task.ps1`. The installer registers a `ClearWin AdminHelper` scheduled task with `RunLevel=Highest` and writes a per-install token; the web bootstrapper remains unsigned. `SHA256SUMS.txt` was refreshed after the rebuild.

Positive controls that **do** exist in code (`SOURCE-CONFIRMED`, not a substitute for signing): ephemeral 32-byte bridge token with Origin/Referer checks in `LocalWebBridge.cs`, web-action allowlist in `WebUiHost.cs`, and AdminHelper named-pipe parent-PID authentication in `AdminHelperProgram.cs`.

**Developer Whitelist (`MEASURED`, 2026-11-25):** `src/DevWhitelist.cs` is compiled into both `ClearWin.exe` and `ClearWin.Background.dll`. `ProcessWhitelist.json` is created once (writable app folder, otherwise `%LOCALAPPDATA%\ClearWin`) with 6 default names: `WorkBuddyAI`, `opencode-cli`, `Code`, `devenv`, `AgentHost`, `ClearWin`. `TryKill()` in `SmartAgent.HybridAI.cs` now bypasses any whitelisted process and writes `Bypassed [Name] - Whitelisted` to `agenthost.log`; verified by probe (`WorkBuddyAI=True`, `opencode-cli=True`, `notepad=False`, bypass line present). The TrayHost "Developer Whitelist" toggle now calls `DevWhitelist.SetEnabled()` and persists to the JSON file; the file is not re-read on every tick.

---

## 4. Testing and validation — PARTIAL, NO NEW PASS RATE CLAIMED

- **Test registration:** `src/TestEntry.cs` contains **173 `Run("...")` registrations** (137 `Test...Public` methods in `UnitTests.cs`, 32 in `OptimizationAITest.cs`). Counted from source (`SOURCE-CONFIRMED`). **The suite was not executed in this review**, so no "173/173 passed" claim is made here (`UNVERIFIED`).
- **Tweaks:** 27 tweak folders exist. **4 of 27 require VM validation** before production use and remain locked as `NOT TESTED`:
  `disable-dynamic-ticking`, `disable-hpet`, `optimize-network-settings`, `set-services-to-manual`.
- **Model:** fresh installs require injection of a pre-trained **`ml_nn_v2.dat`**. That file is **absent from the repository** (`SOURCE-CONFIRMED` by full-tree search). `Resources/AI/ai_baseline.json` is the hybrid weight baseline, **not** a trained `ml_nn_v2.dat`; without the trained checkpoint, cold-start neural behaviour is not production-validated.
- Historical numbers **127 / 158 / 173** in older documents refer to different earlier points in time and are not a single agreed current result.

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
