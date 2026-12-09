# Security policy — ClearWin

ClearWin changes Windows configuration: registry keys, service start types,
power plans, process priorities and, for four locked tweaks, boot data. This
file states what the project does about that, what it does not do, and how to
report a problem.

## Reporting a vulnerability

Open a private security advisory on the repository rather than a public issue:
`https://github.com/m08981595-max/ClearWin-AI/security/advisories/new`

Include the version, the affected file, and a reproduction if you have one.
Expect a reply within 7 days.

## Threat model

**What ClearWin defends against**

- A local web page driving the app. The WebView2 bridge on `127.0.0.1:27219`
  requires a 32-byte ephemeral token on every mutating request, and validates
  `Origin`, `Referer` and `Sec-Fetch-Site`. Requests with no `Origin` and no
  `Referer` are refused (`LocalWebBridge.cs`).
- Path traversal through the bridge's file serving. The resolved path is
  prefix-checked after appending a directory separator.
- An unrelated process using the elevated helper. `ClearWin.AdminHelper.exe`
  authenticates its named-pipe client by PID
  (`GetNamedPipeClientProcessId`) and refuses anyone but the expected parent
  (`AdminHelperProgram.cs`).
- Hijacked tweak scripts. `apply.ps1` / `undo.ps1` paths are verified, and
  reparse points plus registry hijack patterns (IFEO, Run/RunOnce, Winlogon)
  are blocked.
- A destructive tweak running without consent. Every action routes through
  `ActionPolicyGate.Evaluate()`, and the high-impact tweaks require an
  explicit environment opt-in *and* a confirmation dialog.

**What ClearWin does NOT defend against**

- A local process that can already read files and open sockets on your machine.
  The bridge token is injected into the served HTML, so a local process can
  fetch `http://127.0.0.1:27219/` and read it. The allowlist limits what can be
  done with it, but this is a real limitation of the current design, not a
  theoretical one.
- A token comparison that is not constant-time (`string.Equals`).
- `/api/metrics` is served without a token, so system metrics are readable by
  any local process.
- Tampering with the binaries themselves. The release artifacts are **not
  trusted by Authenticode on a clean machine** — see below.

## Signing status

Measured 2026-12-09 on the development machine:

| Artifact | Status |
|---|---|
| `release/v2.7.7/ClearWin-Setup-2.7.7.exe` | Signed by a self-signed `CN=ClearWin Technologies`, timestamped by DigiCert, but the chain ends in an **untrusted root** (`UnknownError`) |
| `release/v2.7.7/ClearWin-WebInstaller.exe` | **NotSigned** |

The signing certificate is self-signed and is not in any trust store on this
machine. A self-signed certificate never transfers trust to another machine.
**Distribution requires a CA-issued code-signing certificate.** Until then,
SmartScreen and Defender will warn on any machine that is not the developer's.

## The four locked tweaks

`disable-hpet`, `disable-dynamic-ticking`, `optimize-network-settings` and
`set-services-to-manual` are blocked from production execution. They exit with
code 3 unless `CLEARWIN_ALLOW_DEFERRED_VM_TWEAKS=YES`, and `Program.cs` clears
that variable at startup, so the shipping app can never set it.

Two of them change BCD boot data. They must be validated in an isolated VM
before being enabled: `tools/vm-tweak-validation.ps1` plus
`ClearWin-VM-Tweak-Validation.wsb`.

All four now refuse to apply if `TweakBackupEngine.ps1` is missing, because
without a recorded pre-state the change cannot be rolled back.

## Supported versions

Only the current `main` branch is supported. Older release folders
(`release/v2.7.3` … `v2.7.6`) are kept for history and are not patched.

## Known limitations

- `ml_nn_v2.dat` is absent, so the neural path starts from random weights on a
  fresh install. Cold-start behaviour is not production-validated.
- The policy weight trainer was trained against a hand-written physics oracle,
  not against measured outcomes. Its 100% agreement figure measures how well it
  reproduces that oracle, not whether the oracle is right. A measurement layer
  (`OutcomeProbe`) and a shadow mode now exist to replace it; the retrained
  policy has not been produced yet.
- 4 of 27 tweaks remain unverified in a VM.
