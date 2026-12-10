using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ClearWin.AdminHelper
{
    public static class AdminHelperProgram
    {
        [System.Runtime.InteropServices.DllImport("ntdll.dll")]
        private static extern uint NtSetSystemInformation(int InfoClass, IntPtr Info, int Length);

        [System.Runtime.InteropServices.DllImport("ntdll.dll")]
        private static extern int RtlAdjustPrivilege(int Privilege, bool Enable, bool CurrentThread, out bool Enabled);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle Pipe, out uint ClientProcessId);

        // SECURITY-FIX2 N-02: resolve the connecting client's FULL image path (never trust a
        // client-supplied path, and never rely on Process.MainModule which can throw for
        // protected/elevated targets). OpenProcess with PROCESS_QUERY_LIMITED_INFORMATION is
        // sufficient for QueryFullProcessImageName and works cross-integrity for same-user
        // processes when the caller is elevated (the helper runs as Highest).
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, EntryPoint = "QueryFullProcessImageNameW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        private const int SystemMemoryListInformation = 80;

        private static volatile bool _running = true;
        private static DateTime _lastActivity = DateTime.UtcNow;
        private static readonly TimeSpan IDLE_TIMEOUT = TimeSpan.FromMinutes(30);

        private static readonly System.Collections.Generic.HashSet<string> _knownTweaks =
            new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "align-taskbar-left",
            "debloat-windows",
            "detailed-bsod",
            "disable-background-ms-store-apps",
            "disable-copilot",
            "disable-core-isolation",
            "disable-defender-rtp",
            "disable-dynamic-ticking",
            "disable-fast-startup",
            "disable-gamebar",
            "disable-hibernation",
            "disable-hpet",
            "disable-location-tracking",
            "disable-lockscreen-tips",
            "disable-mouse-acceleration",
            "disable-wifi-sense",
            "enable-dark-mode",
            "enable-end-task-right-click",
            "optimize-network-settings",
            "optimize-nvidia-settings",
            "remove-gaming-apps",
            "remove-onedrive",
            "revert-context-menu",
            "run-disk-cleanup",
            "set-services-to-manual",
            "set-time-utc",
            "ultimate-performance-plan"
        };

        public static int Main(string[] args)
        {
            string pipeName = null;
            string expectedToken = null;
            string tokenFilePath = null;
            bool ephemeralToken = false;
            int parentPid = -1;

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Equals("--pipe", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    pipeName = args[++i];
                }
                else if (args[i].Equals("--token", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    expectedToken = args[++i];
                }
                // SECURITY-FIX F-09: accept the shared token out-of-band via a restricted file so
                // the secret never appears on the command line (WMI Win32_Process.CommandLine,
                // ETW, and the Scheduled Task XML are all world-/user-readable).
                else if (args[i].Equals("--token-file", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    tokenFilePath = args[++i];
                }
                else if (args[i].Equals("--ephemeral-token", StringComparison.OrdinalIgnoreCase))
                {
                    ephemeralToken = true;
                }
                else if (args[i].Equals("--parent", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    int.TryParse(args[++i], out parentPid);
                }
            }

            // SECURITY-FIX F-09: resolve the token from the file when not given inline. The file is
            // deleted immediately after reading when --ephemeral-token is set (UAC-session helper);
            // the Scheduled Task helper keeps its ACL-restricted token file across logons.
            if (string.IsNullOrEmpty(expectedToken) && !string.IsNullOrEmpty(tokenFilePath))
            {
                try { expectedToken = File.ReadAllText(tokenFilePath).Trim(); }
                catch { }
                if (ephemeralToken)
                {
                    try { if (File.Exists(tokenFilePath)) File.Delete(tokenFilePath); } catch { }
                }
            }

            if (string.IsNullOrEmpty(pipeName) || string.IsNullOrEmpty(expectedToken))
            {
                Console.Error.WriteLine("Error: Missing required security arguments --pipe and --token/--token-file.");
                return 1;
            }

            // Security hardening: clear any inherited test/sandbox override environment variables
            try
            {
                Environment.SetEnvironmentVariable("CLEARWIN_ALLOW_DEFERRED_VM_TWEAKS", null);
                Environment.SetEnvironmentVariable("CLEARWIN_TEST_MODE", null);
                Environment.SetEnvironmentVariable("CLEARWIN_TEST_REG_PREFIX", null);
                Environment.SetEnvironmentVariable("CLEARWIN_TEST_BACKUP_DIR", null);
            }
            catch { }

            // Monitor parent process if specified: auto-exit when parent terminates
            if (parentPid > 0)
            {
                StartParentWatchdog(parentPid);
            }

            // Start idle timeout watchdog
            StartIdleWatchdog();

            try
            {
                RunIpcServer(pipeName, expectedToken, parentPid);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Helper fatal error: " + ex.Message);
                return 2;
            }
        }

        private static void StartParentWatchdog(int parentPid)
        {
            var t = new Thread(() =>
            {
                try
                {
                    var parent = Process.GetProcessById(parentPid);
                    parent.WaitForExit();
                }
                catch { }
                finally
                {
                    _running = false;
                    Environment.Exit(0);
                }
            })
            {
                IsBackground = true,
                Name = "ParentProcessWatchdog"
            };
            t.Start();
        }

        private static void StartIdleWatchdog()
        {
            var t = new Thread(() =>
            {
                while (_running)
                {
                    Thread.Sleep(10000);
                    if (DateTime.UtcNow - _lastActivity > IDLE_TIMEOUT)
                    {
                        _running = false;
                        Environment.Exit(0);
                    }
                }
            })
            {
                IsBackground = true,
                Name = "IdleWatchdog"
            };
            t.Start();
        }

        private static void RunIpcServer(string pipeName, string expectedToken, int expectedParentPid)
        {
            // Set up restrictive PipeSecurity: Current User and Administrators only
            var pipeSecurity = new PipeSecurity();
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser != null)
            {
                pipeSecurity.AddAccessRule(new PipeAccessRule(
                    currentUser,
                    PipeAccessRights.ReadWrite,
                    AccessControlType.Allow));
            }
            var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            pipeSecurity.AddAccessRule(new PipeAccessRule(
                adminSid,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));

            while (_running)
            {
                NamedPipeServerStream server = null;
                try
                {
                    server = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.InOut,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        8192,
                        8192,
                        pipeSecurity);

                    server.WaitForConnection();
                    _lastActivity = DateTime.UtcNow;

                    // SECURITY-FIX F-01/F-10: client identity verification is now MANDATORY for
                    // every connection. Previously "--parent 0" (the value baked into the
                    // Scheduled Task registration) skipped the check entirely, letting any
                    // same-user process — including medium-integrity browser children — connect
                    // and drive elevated kills/tweaks. When the launcher knows the parent PID it
                    // must match exactly; otherwise the connecting process image must be one of
                    // the legitimate ClearWin executables (ClearWin.exe / AgentHost.exe).
                    string verifyDetail;
                    if (!IsAuthorizedClient(server, expectedParentPid, out verifyDetail))
                    {
                        Console.Error.WriteLine("Security Alert: Connection rejected (" + verifyDetail + ").");
                        try
                        {
                            using (var errWriter = new StreamWriter(server, Encoding.UTF8) { AutoFlush = true })
                            {
                                errWriter.WriteLine("{\"success\":false,\"error\":\"CLIENT_NOT_AUTHORIZED\",\"message\":\"Unauthorized client process.\"}");
                            }
                        }
                        catch { }
                        try { server.Disconnect(); } catch { }
                        continue;
                    }

                    using (var reader = new StreamReader(server, Encoding.UTF8))
                    using (var writer = new StreamWriter(server, Encoding.UTF8) { AutoFlush = true })
                    {
                        // 1. Handshake verification within 5 seconds
                        string handshakeLine = ReadLineWithTimeout(reader, 5000);
                        if (string.IsNullOrEmpty(handshakeLine) || !ValidateHandshake(handshakeLine, expectedToken))
                        {
                            writer.WriteLine("{\"success\":false,\"error\":\"AUTHENTICATION_FAILED\"}");
                            server.Disconnect();
                            continue;
                        }

                        writer.WriteLine("{\"success\":true,\"status\":\"AUTHENTICATED\",\"message\":\"ClearWin Admin Helper Ready\"}");

                        // 2. Command processing loop
                        while (_running && server.IsConnected)
                        {
                            string requestJson = reader.ReadLine();
                            if (requestJson == null) break; // Client disconnected
                            _lastActivity = DateTime.UtcNow;

                            string responseJson = ProcessPrivilegedRequest(requestJson);
                            writer.WriteLine(responseJson);

                            if (requestJson.IndexOf("\"session.shutdown\"", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                _running = false;
                                break;
                            }
                        }
                    }
                }
                catch (IOException) { }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("IPC Error: " + ex.Message);
                }
                finally
                {
                    if (server != null)
                    {
                        try { server.Dispose(); } catch { }
                    }
                }

                if (!_running) break;
            }
        }

        private static string ReadLineWithTimeout(StreamReader reader, int timeoutMs)
        {
            var task = reader.ReadLineAsync();
            if (task.Wait(timeoutMs))
            {
                return task.Result;
            }
            return null;
        }

        // SECURITY-FIX F-01/F-10: image-name allowlist of legitimate AdminHelper clients.
        // HelperIpc.cs is compiled into ClearWin.exe; the background agent runs as AgentHost.exe.
        // SECURITY-FIX2 N-02: the NAME alone is spoofable (any binary renamed to agenthost.exe
        // from %TEMP%/Downloads passes). It is now only the first gate; the connecting process's
        // full image path must ALSO reside under a trusted install root (see IsAuthorizedClient).
        private static readonly System.Collections.Generic.HashSet<string> AllowedClientImages =
            new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "clearwin",
            "agenthost"
        };

        private static bool IsAuthorizedClient(NamedPipeServerStream server, int expectedParentPid, out string detail)
        {
            detail = null;
            uint clientPid;
            if (!GetNamedPipeClientProcessId(server.SafePipeHandle, out clientPid) || clientPid == 0)
            {
                detail = "CLIENT_PID_UNAVAILABLE";
                return false;
            }

            if (expectedParentPid > 0)
            {
                // Exact parent-PID match (UAC-session helper launched by AdminSessionManager with
                // --parent): the launcher itself is the trusted identity here; unchanged by N-02.
                if (clientPid != (uint)expectedParentPid)
                {
                    detail = "CLIENT_PID_MISMATCH";
                    return false;
                }
                detail = "PID_MATCH";
                return true;
            }

            try
            {
                using (Process p = Process.GetProcessById((int)clientPid))
                {
                    string imageName = p.ProcessName ?? string.Empty;
                    if (!AllowedClientImages.Contains(imageName))
                    {
                        // SECURITY-FIX2 N-02: log the rejection (Console.Error is written by the
                        // caller in RunIpcServer; this appends the dedicated rejection audit line).
                        detail = "CLIENT_IMAGE_NOT_ALLOWED:" + imageName;
                        LogClientRejection(clientPid, imageName, null, detail);
                        return false;
                    }

                    // SECURITY-FIX2 N-02: name allowlist passed — now enforce that the connecting
                    // process image path lies under a trusted install root. Path is resolved
                    // server-side via OpenProcess + QueryFullProcessImageNameW; anything outside
                    // the trusted root (or unresolvable) is rejected fail-closed.
                    string imagePath;
                    if (!TryGetProcessImagePath(clientPid, out imagePath))
                    {
                        detail = "CLIENT_IMAGE_PATH_UNRESOLVABLE:" + imageName;
                        LogClientRejection(clientPid, imageName, null, detail);
                        return false;
                    }

                    if (!IsUnderTrustedRoot(imagePath))
                    {
                        detail = "CLIENT_IMAGE_OUTSIDE_TRUSTED_ROOT:" + imageName + " @" + imagePath;
                        LogClientRejection(clientPid, imageName, imagePath, detail);
                        return false;
                    }

                    detail = "IMAGE_ALLOWLIST_OK:" + imageName + " @" + imagePath;
                    return true;
                }
            }
            catch
            {
                // Process already exited or identity not retrievable: fail closed.
                detail = "CLIENT_IDENTITY_UNVERIFIABLE";
                return false;
            }
        }

        // SECURITY-FIX2 N-02: trusted roots derived from the helper's OWN location:
        //   1. the directory containing ClearWin.AdminHelper.exe (e.g. %LOCALAPPDATA%\ClearWin
        //      for per-user installs, or the install root for machine-wide installs);
        //   2. its parent directory (install root, e.g. {app} when the helper sits in {app}\bin
        //      or the AgentHost folder layout places it one level below the app root).
        // Deliberately NOT broadened to %LOCALAPPDATA%\ClearWin unconditionally: in machine-wide
        // installs (helper under Program Files) that would re-open a rename-bypass hole for
        // same-user malware dropping a fake agenthost.exe into the user profile.
        private static bool IsUnderTrustedRoot(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath)) return false;
            try
            {
                string helperLocation = System.Reflection.Assembly.GetExecutingAssembly().Location ?? string.Empty;
                string helperDir = Path.GetDirectoryName(helperLocation);
                if (string.IsNullOrEmpty(helperDir)) return false;
                helperDir = Path.GetFullPath(helperDir)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

                string candidate = Path.GetFullPath(fullPath);
                if (candidate.StartsWith(helperDir, StringComparison.OrdinalIgnoreCase)) return true;

                string parentDir = Path.GetDirectoryName(helperDir.TrimEnd(Path.DirectorySeparatorChar));
                if (!string.IsNullOrEmpty(parentDir))
                {
                    parentDir = Path.GetFullPath(parentDir)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (candidate.StartsWith(parentDir, StringComparison.OrdinalIgnoreCase)) return true;
                }
                return false;
            }
            catch
            {
                return false; // Fail closed on any resolution error.
            }
        }

        private static bool TryGetProcessImagePath(uint pid, out string imagePath)
        {
            imagePath = null;
            IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (handle == IntPtr.Zero) return false;
            try
            {
                var sb = new StringBuilder(1024);
                uint size = (uint)sb.Capacity;
                if (!QueryFullProcessImageName(handle, 0, sb, ref size)) return false;
                string path = sb.ToString();
                if (string.IsNullOrEmpty(path)) return false;
                imagePath = Path.GetFullPath(path);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                try { CloseHandle(handle); } catch { }
            }
        }

        // SECURITY-FIX2 N-02: dedicated rejection audit log next to the helper executable.
        // ClearWinAuditLogger is NOT compiled into ClearWin.AdminHelper.exe (the helper csproj
        // includes only AdminHelperProgram.cs), so it is not cheaply reachable here; this
        // helper_rejections.log (timestamp + pid + image + path + reason) is the audit trail.
        // The caller in RunIpcServer also writes the rejection to Console.Error.
        private static void LogClientRejection(uint clientPid, string imageName, string imagePath, string reason)
        {
            try
            {
                string helperDir = Path.GetDirectoryName(
                    System.Reflection.Assembly.GetExecutingAssembly().Location ?? string.Empty);
                if (string.IsNullOrEmpty(helperDir)) return;
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") +
                    " [REJECT] pid=" + clientPid.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    " image=" + (imageName ?? string.Empty) +
                    " path=" + (imagePath ?? string.Empty) +
                    " reason=" + (reason ?? string.Empty) +
                    Environment.NewLine;
                File.AppendAllText(Path.Combine(helperDir, "helper_rejections.log"), line);
            }
            catch
            {
                // Logging must never turn a rejection into a crash.
            }
        }

        /// <summary>
        /// Constant-time string comparison. .NET Framework 4.7.2 lacks
        /// CryptographicOperations.FixedTimeEquals, so the XOR accumulator below avoids leaking
        /// the token through response timing on the handshake check.
        /// </summary>
        private static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null) return false;
            int diff = a.Length ^ b.Length;
            int n = Math.Min(a.Length, b.Length);
            for (int i = 0; i < n; i++)
            {
                diff |= a[i] ^ b[i];
            }
            return diff == 0;
        }

        public static bool ValidateHandshake(string line, string expectedToken)
        {
            if (string.IsNullOrEmpty(line)) return false;
            string token = ExtractJsonField(line, "token");
            // SECURITY-FIX F-15: constant-time token comparison (was String.Equals).
            return !string.IsNullOrEmpty(token) && FixedTimeEquals(token, expectedToken);
        }

        /// <summary>
        /// Validates and executes privileged actions against the Helper's own immutable security gate.
        /// Rejects arbitrary shell commands, invalid paths, and unapproved ActionIds.
        /// </summary>
        public static string ProcessPrivilegedRequest(string json)
        {
            string reqId = ExtractJsonField(json, "requestId");
            string actionId = ExtractJsonField(json, "actionId");
            string target = ExtractJsonField(json, "target");

            if (string.IsNullOrEmpty(actionId))
            {
                return BuildErrorResponse(reqId, "MISSING_ACTION_ID", "actionId field is required.");
            }

            // Security Gate 1: Check against Helper Allowlist
            switch (actionId.ToLowerInvariant())
            {
                case "ping":
                    return BuildSuccessResponse(reqId, "PONG", "ClearWin Admin Helper is connected and active.", null);

                case "process.kill":
                    return ExecuteElevatedKill(reqId, target);

                case "session.shutdown":
                    return BuildSuccessResponse(reqId, "SHUTTING_DOWN", "Admin helper session closing gracefully.", null);

                case "system.flush_dns":
                    return ExecuteDnsFlush(reqId);

                case "system.purge_standby":
                    return ExecutePurgeStandby(reqId);

                case "system.create_restore_point":
                    return ExecuteCreateRestorePoint(reqId, target);

                case "tweak.apply":
                    return ExecuteTweak(reqId, target, "apply.ps1");

                case "tweak.undo":
                    return ExecuteTweak(reqId, target, "undo.ps1");

                default:
                    return BuildErrorResponse(reqId, "POLICY_VIOLATION_UNKNOWN_ACTION",
                        "Action '" + actionId + "' is not approved in the Admin Helper privileged allowlist.");
            }
        }

        /// <summary>
        /// Kill relays are only reachable after a successful token handshake (enforced
        /// by RunIpcServer before the command loop). Additional in-process gates:
        /// numeric PID, critical system process blocklist, self-kill protection.
        /// </summary>
        private static string ExecuteElevatedKill(string reqId, string target)
        {
            if (string.IsNullOrEmpty(target) || !Regex.IsMatch(target, @"^\d{1,10}$"))
            {
                return BuildErrorResponse(reqId, "INVALID_PID", "process.kill target must be a numeric process id.");
            }

            int pid;
            if (!int.TryParse(target, out pid) || pid <= 4)
            {
                return BuildErrorResponse(reqId, "INVALID_PID", "Process id out of permitted range.");
            }

            if (pid == Process.GetCurrentProcess().Id)
            {
                return BuildErrorResponse(reqId, "SELF_KILL_BLOCKED", "The Helper refuses to terminate itself.");
            }

            string name;
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    name = p.ProcessName;
                }
            }
            catch (ArgumentException)
            {
                return BuildErrorResponse(reqId, "PROCESS_NOT_FOUND", "No running process with id " + pid + ".");
            }
            catch (Exception ex)
            {
                return BuildErrorResponse(reqId, "PROCESS_QUERY_FAILED", ex.Message);
            }

            // Critical-process blocklist mirrors the engine's own protected set.
            string lower = (name ?? string.Empty).ToLowerInvariant();
            if (lower == "system" || lower == "idle" || lower == "memcompression" ||
                lower == "svchost" || lower == "lsass" || lower == "winlogon" ||
                lower == "csrss" || lower == "smss" || lower == "services" ||
                lower == "wininit" || lower == "dwm" || lower == "explorer" ||
                lower == "msmpeng" || lower == "clearwin.adminhelper")
            {
                return BuildErrorResponse(reqId, "PROTECTED_PROCESS",
                    "Process '" + name + "' is on the Helper's protected blocklist and cannot be killed.");
            }

            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    p.Kill();
                    if (!p.WaitForExit(3000))
                    {
                        return BuildErrorResponse(reqId, "KILL_TIMEOUT",
                            "Kill signal sent but process '" + name + "' did not exit within 3s.");
                    }
                }
                return BuildSuccessResponse(reqId, "KILLED",
                    "Process '" + name + "' (pid " + pid + ") terminated with elevated privileges.", null);
            }
            catch (AggregateException)
            {
                // Kill() aggregates the child exit race; re-check whether the process is gone.
                try
                {
                    using (Process check = Process.GetProcessById(pid)) { }
                    return BuildErrorResponse(reqId, "KILL_FAILED", "Process '" + name + "' survived the kill signal.");
                }
                catch
                {
                    return BuildSuccessResponse(reqId, "KILLED",
                        "Process '" + name + "' (pid " + pid + ") is gone after kill.", null);
                }
            }
            catch (Exception ex)
            {
                return BuildErrorResponse(reqId, "KILL_FAILED", ex.Message);
            }
        }

        private static string ExecuteDnsFlush(string reqId)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "ipconfig.exe",
                    Arguments = "/flushdns",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null)
                    {
                        return BuildErrorResponse(reqId, "DNS_FLUSH_START_FAILED", "Failed to start ipconfig.exe.");
                    }
                    var sbOut = new StringBuilder();
                    var sbErr = new StringBuilder();
                    p.OutputDataReceived += (s, e) => { if (e.Data != null) sbOut.AppendLine(e.Data); };
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) sbErr.AppendLine(e.Data); };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();

                    if (!p.WaitForExit(10000))
                    {
                        try { p.Kill(); } catch { }
                        return BuildErrorResponse(reqId, "DNS_FLUSH_TIMEOUT", "ipconfig /flushdns timed out.");
                    }
                    p.WaitForExit();
                    if (p.ExitCode != 0)
                    {
                        string errDetail = sbErr.ToString().Trim();
                        if (string.IsNullOrEmpty(errDetail)) errDetail = sbOut.ToString().Trim();
                        if (string.IsNullOrEmpty(errDetail)) errDetail = "ipconfig exited with code " + p.ExitCode;
                        return BuildErrorResponse(reqId, "DNS_FLUSH_FAILED", errDetail);
                    }
                    return BuildSuccessResponse(reqId, "SUCCESS", "DNS cache flushed and verified (exit code 0).", null);
                }
            }
            catch (Exception ex)
            {
                return BuildErrorResponse(reqId, "DNS_FLUSH_FAILED", ex.Message);
            }
        }

        private static string ExecutePurgeStandby(string reqId)
        {
            IntPtr p = IntPtr.Zero;
            try
            {
                bool prev;
                RtlAdjustPrivilege(19, true, false, out prev); // SeProfileSingleProcessPrivilege / Quota

                try
                {
                    IntPtr pFlush = System.Runtime.InteropServices.Marshal.AllocHGlobal(4);
                    System.Runtime.InteropServices.Marshal.WriteInt32(pFlush, 3); // MemoryFlushModifiedList
                    NtSetSystemInformation(SystemMemoryListInformation, pFlush, 4);
                    System.Runtime.InteropServices.Marshal.FreeHGlobal(pFlush);
                }
                catch { }

                p = System.Runtime.InteropServices.Marshal.AllocHGlobal(4);
                System.Runtime.InteropServices.Marshal.WriteInt32(p, 4); // MemoryPurgeStandbyList
                uint status = NtSetSystemInformation(SystemMemoryListInformation, p, 4);
                if (status == 0)
                {
                    return BuildSuccessResponse(reqId, "SUCCESS", "Standby memory list purged via NtSetSystemInformation.", null);
                }
                return BuildErrorResponse(reqId, "STANDBY_PURGE_NTSTATUS_" + status.ToString("X"), "NtSetSystemInformation returned status 0x" + status.ToString("X"));
            }
            catch (Exception ex)
            {
                return BuildErrorResponse(reqId, "STANDBY_PURGE_FAILED", ex.Message);
            }
            finally
            {
                if (p != IntPtr.Zero) System.Runtime.InteropServices.Marshal.FreeHGlobal(p);
            }
        }

        private static string ExecuteCreateRestorePoint(string reqId, string description)
        {
            string desc = string.IsNullOrEmpty(description) ? "ClearWin Restore Point" : description;
            desc = Regex.Replace(desc, @"[^a-zA-Z0-9\s_\-\.]", ""); // sanitize
            if (string.IsNullOrWhiteSpace(desc)) desc = "ClearWin Restore Point";

            string marker = Path.Combine(Path.GetTempPath(), "clearwin_admin_rp_" + Guid.NewGuid().ToString("N") + ".txt");
            string escapedMarker = marker.Replace("'", "''");
            string psCommand = string.Format(
                "$ErrorActionPreference = 'Stop'; try {{ Checkpoint-Computer -Description '{0}' -RestorePointType 'MODIFY_SETTINGS' -ErrorAction Stop; 'OK' | Set-Content -LiteralPath '{1}' -Encoding UTF8; exit 0 }} catch {{ $_.Exception.Message | Set-Content -LiteralPath '{1}' -Encoding UTF8; exit 1 }}",
                desc, escapedMarker);

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-ExecutionPolicy Bypass -NoProfile -NonInteractive -Command \"" + psCommand.Replace("\"", "\\\"") + "\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null)
                    {
                        return BuildErrorResponse(reqId, "RESTORE_POINT_START_FAILED", "Failed to start powershell.exe for Checkpoint-Computer.");
                    }
                    var sbOut = new StringBuilder();
                    var sbErr = new StringBuilder();
                    p.OutputDataReceived += (s, e) => { if (e.Data != null) sbOut.AppendLine(e.Data); };
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) sbErr.AppendLine(e.Data); };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();

                    if (!p.WaitForExit(120000))
                    {
                        try { p.Kill(); } catch { }
                        return BuildErrorResponse(reqId, "RESTORE_POINT_TIMEOUT", "Checkpoint-Computer timed out after 120s.");
                    }
                    p.WaitForExit();

                    string markerResult = File.Exists(marker) ? File.ReadAllText(marker, Encoding.UTF8).Trim() : "";
                    if (p.ExitCode != 0 || !string.Equals(markerResult, "OK", StringComparison.Ordinal))
                    {
                        string errDetail = (!string.IsNullOrWhiteSpace(markerResult) && markerResult != "OK")
                            ? markerResult
                            : (!string.IsNullOrWhiteSpace(sbErr.ToString())
                                ? sbErr.ToString().Trim()
                                : ("Checkpoint-Computer exited with code " + p.ExitCode + " without verification marker."));
                        return BuildErrorResponse(reqId, "RESTORE_POINT_EXIT_" + p.ExitCode, errDetail);
                    }
                    return BuildSuccessResponse(reqId, "SUCCESS", "Restore point created and verified (" + desc + ").", null);
                }
            }
            catch (Exception ex)
            {
                return BuildErrorResponse(reqId, "RESTORE_POINT_FAILED", ex.Message);
            }
            finally
            {
                try { if (File.Exists(marker)) File.Delete(marker); } catch { }
            }
        }

        private static string ExecuteTweak(string reqId, string target, string scriptName)
        {
            // SEC-02: Strictly validate scriptName
            if (!string.Equals(scriptName, "apply.ps1", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(scriptName, "undo.ps1", StringComparison.OrdinalIgnoreCase))
            {
                return BuildErrorResponse(reqId, "INVALID_SCRIPT_NAME", "Only apply.ps1 and undo.ps1 scripts may be executed.");
            }

            if (string.IsNullOrEmpty(target) || !Regex.IsMatch(target, @"^[a-zA-Z0-9\-]+$") || target.Length > 64)
            {
                return BuildErrorResponse(reqId, "INVALID_TARGET", "Target tweak name contains invalid characters or exceeds maximum length.");
            }

            // SEC-02: Verify target is part of known tweak structure
            if (!_knownTweaks.Contains(target))
            {
                return BuildErrorResponse(reqId, "UNKNOWN_TWEAK_TARGET", "Target tweak '" + target + "' is not recognized in the approved tweaks catalog.");
            }

            // Safety Gate: Block deferred or permanently destructive tweaks on apply.ps1
            if (string.Equals(scriptName, "apply.ps1", StringComparison.OrdinalIgnoreCase))
            {
                string tLower = target.ToLowerInvariant();
                if (tLower == "disable-core-isolation" ||
                    tLower == "set-services-manual" || tLower == "set-services-to-manual" ||
                    tLower == "optimize-network" || tLower == "optimize-network-settings" ||
                    tLower == "remove-onedrive" || tLower == "remove-gaming-apps")
                {
                    return BuildErrorResponse(reqId, "BLOCKED_DEFERRED_HIGH_RISK_TWEAK",
                        "This high-risk or irreversible tweak ('" + target + "') is disabled by default for Windows stability protection.");
                }
            }

            // Path containment and anti-hijacking security checks (SEC-02):
            // 1. Locate known Resources\tweaks directory relative to application base directory
            string baseDir = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory);
            string tweaksDir = Path.GetFullPath(Path.Combine(baseDir, "Resources", "tweaks"));
            if (!Directory.Exists(tweaksDir))
            {
                string parentTweaks = Path.GetFullPath(Path.Combine(baseDir, "..", "Resources", "tweaks"));
                if (Directory.Exists(parentTweaks))
                {
                    tweaksDir = parentTweaks;
                }
            }

            if (!Directory.Exists(tweaksDir))
            {
                return BuildErrorResponse(reqId, "TWEAKS_DIRECTORY_NOT_FOUND", "Known Resources\\tweaks structure not found.");
            }

            string canonicalTweaksDir = tweaksDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            // 2. Validate target directory containment and ensure it's not a reparse point (symlink/junction)
            string targetDir = Path.GetFullPath(Path.Combine(canonicalTweaksDir, target));
            string canonicalTargetDir = targetDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            if (!canonicalTargetDir.StartsWith(canonicalTweaksDir, StringComparison.OrdinalIgnoreCase))
            {
                return BuildErrorResponse(reqId, "PATH_TRAVERSAL_DETECTED", "Tweak directory escapes Resources\\tweaks.");
            }

            var dirInfo = new DirectoryInfo(targetDir);
            if (!dirInfo.Exists)
            {
                return BuildErrorResponse(reqId, "TARGET_DIRECTORY_NOT_FOUND", "Tweak directory does not exist: " + target);
            }

            if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return BuildErrorResponse(reqId, "REPARSE_POINT_DETECTED", "Target tweak directory is a reparse point (symlink hijack prevented).");
            }

            // 3. Validate script file containment and ensure it's not a reparse point
            string scriptPath = Path.GetFullPath(Path.Combine(targetDir, scriptName));

            if (!scriptPath.StartsWith(canonicalTargetDir, StringComparison.OrdinalIgnoreCase))
            {
                return BuildErrorResponse(reqId, "PATH_TRAVERSAL_DETECTED", "Script path escapes target directory.");
            }

            var fileInfo = new FileInfo(scriptPath);
            if (!fileInfo.Exists)
            {
                return BuildErrorResponse(reqId, "SCRIPT_NOT_FOUND", "Tweak script not found: " + target + "/" + scriptName);
            }

            if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return BuildErrorResponse(reqId, "REPARSE_POINT_DETECTED", "Tweak script file is a reparse point (symlink hijack prevented).");
            }

            // SECURITY-FIX F-01 (tweak integrity): when the catalog ships a SHA-256 manifest
            // (Resources\tweaks\tweak_manifest.sha256), verify the script hash BEFORE elevated
            // execution. This detects tampering of the (per-user installs: user-writable)
            // tweaks folder. Residual risk, documented: an attacker with write access to the
            // catalog could also rewrite the manifest; full protection requires the catalog to
            // live in an admin-only location (HKLM/Program Files) — see FIXES_SECURITY_LOG.md.
            if (!VerifyTweakScriptIntegrity(targetDir, scriptName))
            {
                return BuildErrorResponse(reqId, "TWEAK_INTEGRITY_FAILED",
                    "Tweak script '" + target + "/" + scriptName + "' failed SHA-256 integrity verification against the catalog manifest.");
            }

            var sw = Stopwatch.StartNew();
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = string.Format("-ExecutionPolicy Bypass -NoProfile -NonInteractive -WindowStyle Hidden -File \"{0}\"", scriptPath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using (var p = Process.Start(psi))
                {
                    var sbOut = new StringBuilder();
                    var sbErr = new StringBuilder();
                    p.OutputDataReceived += (s, e) => { if (e.Data != null) sbOut.AppendLine(e.Data); };
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) sbErr.AppendLine(e.Data); };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();

                    if (!p.WaitForExit(120000))
                    {
                        try { p.Kill(); } catch { }
                        return BuildErrorResponse(reqId, "TIMEOUT", "Tweak execution timed out after 120s.");
                    }
                    p.WaitForExit();
                    sw.Stop();

                    bool ok = (p.ExitCode == 0);
                    string output = sbOut.ToString().Trim();
                    string error = sbErr.ToString().Trim();

                    return string.Format(
                        "{{\"requestId\":\"{0}\",\"success\":{1},\"exitCode\":{2},\"status\":\"{3}\",\"durationMs\":{4},\"output\":\"{5}\",\"error\":\"{6}\"}}",
                        Escape(reqId),
                        ok ? "true" : "false",
                        p.ExitCode,
                        ok ? "VERIFIED_SUCCESS" : "EXECUTION_FAILED",
                        sw.ElapsedMilliseconds,
                        Escape(output),
                        Escape(error));
                }
            }
            catch (Exception ex)
            {
                return BuildErrorResponse(reqId, "EXECUTION_EXCEPTION", ex.Message);
            }
        }

        /// <summary>
        /// SECURITY-FIX F-01: verifies a tweak script against the optional catalog manifest
        /// "tweak_manifest.sha256" located at the root of the tweaks directory. Manifest line
        /// format: "&lt;SHA256-HEX&gt; &lt;target&gt;\&lt;scriptName&gt;". When no manifest ships with
        /// the build the check is skipped (backward compatibility); when a manifest exists but
        /// has no entry for the script — or any IO/parse error occurs — the check fails closed.
        /// </summary>
        private static bool VerifyTweakScriptIntegrity(string targetDir, string scriptName)
        {
            try
            {
                DirectoryInfo parent = Directory.GetParent(targetDir ?? string.Empty);
                if (parent == null) return true;
                string manifestPath = Path.Combine(parent.FullName, "tweak_manifest.sha256");
                if (!File.Exists(manifestPath))
                {
                    // SECURITY-FIX2 N-04 (visibility only): without a manifest the integrity gate
                    // is INERT. Behavior is deliberately kept backward-compatible (no fail-closed
                    // here — existing installs ship no manifest yet and would break until the
                    // manifest-generation tooling lands), BUT an explicit one-time warning is
                    // written to Console.Error and the helper log so the inert gate is visible
                    // in diagnostics. Manifest FORMAT parsing below is unchanged (byte-compatible
                    // with the generator: "<SHA256-HEX> <target>\<scriptName>", '#' comments).
                    WarnManifestMissingOnce(manifestPath);
                    return true;
                }

                string scriptPath = Path.Combine(targetDir, scriptName);
                string actualHash;
                using (var sha = System.Security.Cryptography.SHA256.Create())
                using (var fs = File.OpenRead(scriptPath))
                {
                    actualHash = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToUpperInvariant();
                }

                string targetName = (Path.GetFileName(targetDir ?? string.Empty) ?? string.Empty).ToLowerInvariant();
                string scriptLower = (scriptName ?? string.Empty).ToLowerInvariant();

                foreach (string rawLine in File.ReadAllLines(manifestPath))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                    int sp = line.IndexOf(' ');
                    if (sp <= 0) continue;
                    string expected = line.Substring(0, sp).ToUpperInvariant();
                    string entry = line.Substring(sp + 1).Trim().Replace('/', '\\').ToLowerInvariant();
                    if (string.Equals(entry, targetName + "\\" + scriptLower, StringComparison.Ordinal))
                    {
                        return string.Equals(expected, actualHash, StringComparison.Ordinal);
                    }
                }
                return false; // Manifest exists but does not cover this script: fail closed.
            }
            catch
            {
                return false; // Fail closed on any integrity-check error.
            }
        }

        // SECURITY-FIX2 N-04: one-time warning that the tweak integrity manifest is absent, so
        // the (currently inert) integrity gate is visible in diagnostics. Logged to Console.Error
        // and appended to the shared helper log (%LOCALAPPDATA%\ClearWin\logs\agenthost.log),
        // which is where AdminHelperClient/TrayHost diagnostics already accumulate.
        private static bool _manifestAbsentWarned;

        private static void WarnManifestMissingOnce(string manifestPath)
        {
            if (_manifestAbsentWarned) return;
            _manifestAbsentWarned = true;
            string msg = "SECURITY WARNING (N-04): tweak integrity manifest not found at '" +
                (manifestPath ?? string.Empty) +
                "'; SHA-256 verification of tweak scripts is INERT for this install until a manifest is generated.";
            try { Console.Error.WriteLine("[WARN] " + msg); } catch { }
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ClearWin", "logs");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "agenthost.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") +
                    " [WARN] AdminHelper: " + msg + Environment.NewLine);
            }
            catch
            {
                // Logging must never affect the tweak execution path.
            }
        }

        public static string ExtractJsonField(string json, string key)
        {
            if (string.IsNullOrEmpty(json)) return "";
            try
            {
                int kIdx = json.IndexOf("\"" + key + "\"", StringComparison.OrdinalIgnoreCase);
                if (kIdx < 0) return "";
                int colon = json.IndexOf(':', kIdx);
                if (colon < 0) return "";
                int q1 = json.IndexOf('"', colon);
                if (q1 < 0) return "";
                var sb = new StringBuilder();
                for (int i = q1 + 1; i < json.Length; i++)
                {
                    char c = json[i];
                    if (c == '\\' && i + 1 < json.Length)
                    {
                        char next = json[++i];
                        if (next == '"' || next == '\\' || next == '/') sb.Append(next);
                        else if (next == 'n') sb.Append('\n');
                        else if (next == 'r') sb.Append('\r');
                        else if (next == 't') sb.Append('\t');
                        else sb.Append(next);
                    }
                    else if (c == '"')
                    {
                        return sb.ToString();
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                return "";
            }
            catch { return ""; }
        }

        private static string BuildSuccessResponse(string reqId, string status, string message, string dataJson)
        {
            return string.Format(
                "{{\"requestId\":\"{0}\",\"success\":true,\"status\":\"{1}\",\"message\":\"{2}\"{3}}}",
                Escape(reqId),
                Escape(status),
                Escape(message),
                string.IsNullOrEmpty(dataJson) ? "" : ",\"data\":" + dataJson);
        }

        private static string BuildErrorResponse(string reqId, string errorCode, string message)
        {
            return string.Format(
                "{{\"requestId\":\"{0}\",\"success\":false,\"status\":\"{1}\",\"error\":\"{1}\",\"message\":\"{2}\"}}",
                Escape(reqId),
                Escape(errorCode),
                Escape(message));
        }

        private static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
        }
    }
}
