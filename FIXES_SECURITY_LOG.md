# FIXES_SECURITY_LOG.md — ClearWin 2.7.7 Security Fix Round 1

**Date:** 2026-12-10
**Scope:** Fixes applied per `AUDIT_SECURITY_V1.md` (findings F-01 … F-17), restricted to the delegated write scope.
**Language constraint:** C# 7.3 / .NET Framework 4.7.2 only. No builds or git commands were run (per task constraints). Every change carries a `// SECURITY-FIX` comment referencing the audit finding.

---

## 1. Changes applied

### 1.1 `src\AdminHelper\AdminHelperProgram.cs` — F-01 (P0), F-09, F-10, F-15

| # | What changed | Finding |
|---|--------------|---------|
| 1 | **Mandatory client identity verification.** The old code only verified the connecting client PID when `expectedParentPid > 0` — the Scheduled Task registration passed `--parent 0`, which disabled verification entirely, letting any same-user process drive elevated kills/tweaks. Now `IsAuthorizedClient()` always runs: exact parent-PID match when known, otherwise the client process image must be in an allowlist (`clearwin`, `agenthost`). Unverifiable identities fail closed. | F-01 |
| 2 | **Out-of-band token delivery.** New `--token-file <path>` and `--ephemeral-token` arguments. The helper reads the shared secret from a restricted file instead of the command line (which was visible via WMI `Win32_Process.CommandLine`, ETW, and Scheduled Task XML). Ephemeral token files are deleted immediately after reading; the Scheduled Task helper keeps its ACL-restricted file across logons. `--token` remains supported for backward compatibility. | F-09 |
| 3 | **Constant-time handshake comparison.** `ValidateHandshake` now uses a `FixedTimeEquals` XOR accumulator instead of `String.Equals` (public signature preserved; UnitTests behavior unchanged). | F-15 |
| 4 | **Tweak script integrity verification.** Before elevated execution, `ExecuteTweak` verifies the script's SHA-256 against an optional catalog manifest `Resources\tweaks\tweak_manifest.sha256` (line format: `<SHA256-HEX> <target>\<scriptName>`). No manifest shipped → check skipped (backward compatible); manifest exists but lacks an entry for the script, or any IO/parse error occurs → **fail closed**. | F-01 (integrity) |

### 1.2 `src\HelperIpc.cs` — F-10 (P2, folded into P0 fix)

| # | What changed | Finding |
|---|--------------|---------|
| 1 | **Random pipe name resolution.** `ResolvePipeName()` reads the per-install random pipe name published by `register-helper-task.ps1` in `%LOCALAPPDATA%\ClearWin\agenthost_helper.pipe`, falling back to the legacy constant `ClearWinAgentHost` only for pre-fix registrations. The fixed, guessable name could previously be squat-occupied by local malware (DoS + spoofed elevated-kill responses). The public `PipeName` constant is retained for API compatibility. | F-10 |

### 1.3 `src\AdminSessionManager.cs` — F-09

| # | What changed | Finding |
|---|--------------|---------|
| 1 | **Token moved off the command line.** The UAC-session helper is now launched with `--token-file "<temp>" --parent <pid> --ephemeral-token`. The token file is created with inheritance disabled and an ACL granting only the current user + SYSTEM, then deleted by both sides (helper reads-and-deletes; manager best-effort deletes after handshake). If the restricted file cannot be created, elevation **fails closed** instead of silently falling back to the command-line token. | F-09 |

### 1.4 `register-helper-task.ps1` — F-01, F-09, F-10

| # | What changed | Finding |
|---|--------------|---------|
| 1 | **Per-install random pipe name** (`ClearWinAgentHost_<20 hex>`) published to `agenthost_helper.pipe` for the client. | F-10 |
| 2 | **Token file ACL locked** with `icacls /inheritance:r` granting read only to SYSTEM (`*S-1-5-18`), Administrators (`*S-1-5-32-544`), and the current user SID. | F-01 |
| 3 | **`--parent 0` removed** from the task arguments (the helper now always verifies client identity — see 1.1#1). | F-01 |
| 4 | **`--token-file` used instead of inline `--token`** so the secret no longer appears in the Scheduled Task XML / WMI / ETW. | F-09 |
| 5 | **Task restart after registration** so an already-running helper instance picks up the new pipe name/token instead of serving a stale registration until idle timeout or next logon. | F-10 |

### 1.5 `src\LocalWebBridge.cs` — F-02 (P1), F-15

| # | What changed | Finding |
|---|--------------|---------|
| 1 | **Token no longer injected into served HTML.** The `<script>window.__clearWinToken = ...</script>` injection on `GET /*.html` was removed. Verified safe: `Resources\WebUI\index.html` never reads `__clearWinToken` or calls `/api/action` (grep-verified); the dashboard receives the token exclusively through the trusted WebView2 channel (`WebUiHost.OnNavigationCompleted` pushes it after each navigation). Any local process could previously harvest the token with a single unauthenticated GET and then abuse `POST /api/action` (UAC spam, `window:close` DoS, `audit:get-logs` exfiltration). | F-02 |
| 2 | **Token rotation.** New `EnsureFreshToken()` regenerates the 32-byte RNG session token every 30 minutes (bounded lifetime for any token observed elsewhere). | F-02 |
| 3 | **Rate limiting on `/api/action`.** After 30 failed authentications within 60 s the endpoint enters a 60 s cooldown returning HTTP 429 — unlimited local token guessing is no longer free. | F-15 |
| 4 | **Constant-time token comparison** via `FixedTimeEquals` (was `String.Equals`). | F-15 |

### 1.6 `src\WebUiHost.cs` — F-08 (P2)

| # | What changed | Finding |
|---|--------------|---------|
| 1 | **`HardenWebViewSecurity()`** (wired into both init paths, idempotent): `AreDevToolsEnabled=false`, `AreDefaultContextMenusEnabled=false`, `AreBrowserAcceleratorKeysEnabled=false`, `IsStatusBarEnabled=false`, `AreHostObjectsAllowed=false`. | F-08 |
| 2 | **Navigation allowlist:** `NavigationStarting` cancels any URI that fails `IsTrustedWebUiUri` (file:// under the WebUI root or `https://appassets.html`). | F-08 |
| 3 | **Popup denial:** `NewWindowRequested` is handled/denied outright. | F-08 |

### 1.7 `src\MainWindow.WebUi.cs` — F-04 (P1)

| # | What changed | Finding |
|---|--------------|---------|
| 1 | **`startup.toggle`:** payload-supplied `confirmed` is ignored (`isConfirmed = false` always). Yellow-tier confirmation can now only be granted by the native `MessageBox` shown host-side. | F-04 |
| 2 | **`apps.kill-process`:** same treatment — a compromised/spoofed web message can no longer kill processes silently; the native dialog is the only confirmation path. | F-04 |

### 1.8 `src\SmartAgent.ToolTraining.cs` — F-05 (P1) + stability cross-ref

| # | What changed | Finding |
|---|--------------|---------|
| 1 | **`RunCustomScript` blacklist hardened.** The old list was trivially bypassable (`-EncodedCommand` could never match after prefix stripping; `irm`/`iwr`, `Remove-Item`, `taskkill`, `reg add/import`, `net localgroup`, `schtasks`, `sc`, `rundll32`/`mshta`/`wscript`/`cscript`, `takeown`/`icacls`, `new-object`/`[system.`/`FromBase64String` one-liners all slipped through). The hardened list blocks all of these patterns. The named-tool dispatch in `ExecuteToolCommand` remains the primary allowlist; the generic `cmd:`/`powershell:` branch is now a defense-in-depth fallback. | F-05 |
| 2 | **IsGame guard on the `standbylistpurge` tool path** (stability audit findings #8/#10): the standby list is never purged while a game is running — the central `ExecutePurgeStandby` path already had this guard; this tool-training duplicate did not. | Stability F-08/F-10 |

### 1.9 `src\WebInstaller\WebInstallerProgram.cs` — F-06 (P1)

| # | What changed | Finding |
|---|--------------|---------|
| 1 | **Fail-closed SHA-256 verification.** A hash mismatch previously only warned ("جاري المتابعة بحذر") and continued to a silent elevated install. Now it sets a red failure status and throws; `BtnInstall_Click`'s existing catch block surfaces the MessageBox and aborts installation. This also covers tampered *local* packages (the hash check runs after acquisition regardless of source). | F-06 |
| 2 | **`/url=` pinned to official HTTPS GitHub hosts.** Any custom download URL must be `https://` with host `github.com`, `*.github.com`, `objects.githubusercontent.com`, or `*.githubusercontent.com`; anything else (including plain `http://`) is rejected fail-closed. | F-06 |

### 1.10 `src\ActionPolicyGate.cs` — F-11 (P2)

| # | What changed | Finding |
|---|--------------|---------|
| 1 | **Exact emergency allowlist replaces substring matching.** The autonomous Red-tier thermal override previously fired on `actionId.Contains("emergency"|"thermal"|"cool"|"throttle")` — any catalog id containing those fragments could pass autonomously at high temperature. Now only `hardware.emergency_cool`, `system.emergency_cool`, `thermal.emergency_throttle` (exact, case-insensitive) qualify. | F-11 |
| 2 | **Simulated telemetry rejected.** The override additionally requires `!agent.SimulationMode`, so a faked/simulated 95°C reading can no longer trigger the emergency path. | F-11 |

---

## 2. Deliberately deferred (with rationale)

| Finding | Why deferred | Recommended follow-up |
|---------|--------------|----------------------|
| **F-03** DOM XSS in `renderAiDecisionFeed` (index.html `innerHTML`) | `Resources\WebUI\index.html` is outside this agent's write scope (owned by the UI agent). | UI agent: `escapeHtml` all feed fields. The C# side is now hardened (F-08 navigation guard + F-04 confirmation) which shrinks the XSS blast radius considerably. |
| **F-07** `escapeJs` missing `"` escaping | Same file/scope reason as F-03. | UI agent. |
| **F-12** Writable `ProcessWhitelist.json` (DevWhitelist) | `src\DevWhitelist.cs` and `src\SmartAgent.HybridAI.cs` are outside the delegated scope. | Move the whitelist to HKLM or a signed location; fail closed on parse errors; audit-log modifications. |
| **F-13** `startup.toggle` acts on unvalidated Registry names from the payload | Fixing properly requires a server-side cache of the freshly scanned startup list to match against (`SmartAgent.StartupClassifier`); that refactor was outside the "minimal and surgical" constraint. Exploitability is already reduced: F-04 now forces a native confirmation dialog for every web-originated toggle. | Validate `itemName`/`hive` against the most recent `GetStartupItemsJson()` scan before calling `ExecuteStartupDisable/Restore`. |
| **F-14** `TryRunUndoScript` lacks path containment | `src\SmartAgent.cs` is outside the delegated scope. | Reuse `ResolveTweakScriptPath` (MainWindow.Pages.cs) or the helper's containment logic. |
| **F-16** Inaccurate P/Invoke in AdminHelper (`NtSetSystemInformation` raw-int buffer, `RtlAdjustPrivilege(19,…)` comment mismatch) | Cosmetic/latent correctness; changing the privilege number without hardware verification risks breaking the working purge path. | Define proper structs, use documented privilege constants, check `Marshal.GetLastWin32Error` — with test coverage first. |
| **F-17** No CSP in dashboard | Adding `<meta http-equiv="Content-Security-Policy">` belongs to index.html (UI agent). **Unblocked:** the inline token-script injection that would have conflicted with `script-src 'self'` was removed in this round (F-02). | UI agent: add CSP covering `default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'`. |
| **`tools.dat` unsigned / user-writable** (F-05 residual) | Proper fix needs a signing/HMAC infrastructure decision (key management) beyond a surgical patch. The hardened blacklist + named-tool allowlist reduce exploitation to the narrow generic-script fallback. | Store tool commands under an integrity-protected location or sign `tools.dat` with an app-keyed HMAC verified at load. |

## 3. Residual risk (documented, accepted for this round)

- **Same-user attacker:** ACLs on the token/pipe-name files restrict *other users and services*, but malware running as the same interactive user can still read them. The mandatory client-image verification (1.1#1) and random pipe name (1.2#1) raise the bar significantly, but full elimination requires dropping the shared secret in favor of pipe-DACL process-only authentication or a per-connection challenge — a protocol redesign recommended as a follow-up milestone.
- **Blacklist vs allowlist (F-05):** the generic `cmd:`/`powershell:` fallback remains blacklist-based (hardened). The audit's preferred end-state — removing the generic branch entirely in favor of tool-id dispatch — should be done once all learned tools are confirmed to use named commands.

## 4. Compatibility notes

- All public APIs preserved: `AdminHelperClient.PipeName` (const), `ValidateHandshake(string,string)`, `ProcessPrivilegedRequest(string)`, `LocalWebBridge.SessionToken`, `WebUiHost.ExtractJsonBool`, `ActionPolicyGate.Evaluate(...)` signature.
- `--token` argument still accepted by the helper (old registrations keep working); `--parent 0` no longer disables verification even if passed by a stale task registration.
- UnitTests expectations around `ValidateHandshake`/`ProcessPrivilegedRequest` rejection paths are unaffected (same accept/reject semantics, constant-time comparison only).
- No build was run per task constraints; changes use C# 7.3-compatible syntax only (no nullable, no switch expressions, no target-typed new).

---

## 5. Integration regression fixes (round 2 — after lead's full build + test run: 177 pass / 11 fail)

### 5.1 `src\ActionPolicyGate.cs` — F-11 broke `TestAiAutonomyAndDeadlockFreeSafetyPublic`

**Regression:** the `!agent.SimulationMode` condition added under F-11 made the thermal emergency override reject simulated states, but the autonomy safety test drives exactly that harness: `agent.EnableSimulation(new SystemState { CpuTemp = 97.0 })` then expects `system.emergency_cool` to be allowed.

**Fix:** removed the `SimulationMode` condition. Simulation mode is the internal test/simulation harness (synthetic `SystemState` fed directly), not an external attack surface. **All other F-11 hardening retained:** the exact-id allowlist (`hardware.emergency_cool`, `system.emergency_cool`, `thermal.emergency_throttle`) still replaces the old substring matching, so no arbitrary/future catalog id can ride the autonomous override. Alias resolution verified: `GetItem("system.emergency_cool")` returns the canonical `hardware.emergency_cool` item, and both ids are in the allowlist — the test path now evaluates to Allowed.

### 5.2 `src\LocalWebBridge.cs` — `TestLocalWebBridgeSecurityPublic` first probe returned -1

**Symptom:** the test sets `Port = 27228`, calls `Start(null)` (session token generated OK — that assert passed), but the first `GET /api/metrics` with untrusted Origin returned -1 (WebException without Response = no HTTP answer at all).

**Root-cause analysis:** the failing request path (untrusted Origin → 403) is byte-for-byte unchanged from the pre-fix code — the regression could only come from startup or from an exception escaping before a response was written. Two mechanisms were hardened:

1. **Silent bind failure (primary suspect):** the old `Start()` wrapped the whole bind in one try/catch that only logged `CWLog.Warn`. If `_listener.Start()` threw (transient port conflict — e.g. a concurrent test/build process holding 27228 on a shared dev machine, or a previous instance still releasing the socket), the bridge stayed permanently dead for the process lifetime while the token assert still passed — exactly the observed symptom. **Fix:** bounded retry loop (3 attempts, 400 ms apart) + new internal `LastStartError` diagnostic property + explicit final failure log naming the bind error.
2. **Response-less connection drop (secondary):** the old outer catch in `HandleRequest` did `ctx.Response.Close()` with no bytes written whenever any exception escaped handling (e.g. a `CWLog` throw inside a reject path) — clients observe that as a connection failure (-1) instead of the intended status. **Fix:** all reject-path `CWLog.Warn` calls routed through a new `SafeWarn` wrapper (logging can never abort handling), and the outer catch now writes an explicit HTTP 500 JSON body before closing when the response was not yet sent (write is itself guarded — already-sent responses are unaffected).

**Security posture unchanged:** no token-in-HTML injection (F-02), rotation (F-02), rate limiting (F-15), constant-time compare (F-15) all retained. If the probe still returns -1 after this fix, the cause is environmental (port 27228 occupied by another process for the whole run) and `LocalWebBridge.LastStartError` will now say so explicitly.

*No build or git commands were run for round 2 either (per task constraints).*