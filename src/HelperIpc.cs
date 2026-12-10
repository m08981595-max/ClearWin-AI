using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading.Tasks;

namespace ClearWin.Background
{
    /// <summary>
    /// IPC client for the elevated AdminHelper scheduled task. Compiled into both
    /// ClearWin.exe and ClearWin.Background.dll from the same source file.
    /// Elevated kills are dispatched fire-and-forget on a thread-pool thread with a
    /// per-PID in-flight guard, so the background tick loop never blocks.
    /// </summary>
    public static class AdminHelperClient
    {
        // Kept for API compatibility and diagnostics ONLY. It is no longer used to
        // connect: see ResolvePipeName below (SECURITY-FIX2 N-03).
        public const string PipeName = "ClearWinAgentHost";

        // SECURITY-FIX F-10: register-helper-task.ps1 generates a per-install random pipe
        // name and publishes it in %LOCALAPPDATA%\ClearWin\agenthost_helper.pipe.
        // SECURITY-FIX2 N-03: the client now FAILS CLOSED when the published name is
        // missing/invalid. The previous fallback to the guessable legacy constant let a
        // same-user pipe squatter impersonate the helper and harvest the bearer token
        // sent in the handshake below (TryElevatedKill). AgentHost was fixed the same
        // way (AgentHost\Program.cs ResolvePublishedHelperPipeName). Installs registered
        // before the fix must re-run register-helper-task.ps1 (it republishes the name
        // and restarts the task); until then elevated kills are reported unavailable
        // instead of leaking the token to a squatting pipe.
        private static string ResolvePipeName()
        {
            try
            {
                string pipePath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ClearWin", "agenthost_helper.pipe");
                if (File.Exists(pipePath))
                {
                    string name = File.ReadAllText(pipePath).Trim();
                    if (IsPipeSafeName(name)) return name;
                }
            }
            catch { }
            return null;
        }

        // Same validation rules as the AgentHost side: bounded length, no path/pipe
        // separator or wildcard characters that could redirect the connection.
        private static bool IsPipeSafeName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 64) return false;
            foreach (char c in name)
            {
                if (c == '\\' || c == '/' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|')
                    return false;
            }
            return true;
        }
        private const int ConnectTimeoutMs = 3000;
        private const int ReadTimeoutMs = 5000;

        private static readonly object FlightGate = new object();
        private static readonly HashSet<int> InFlight = new HashSet<int>();

        /// <summary>
        /// Helper integration is available when the installer-issued token exists
        /// and the user has not explicitly disabled the Admin toggle.
        /// </summary>
        public static bool IsHelperEnabled()
        {
            try
            {
                string tokenPath = GetTokenPath();
                if (!File.Exists(tokenPath)) return false;
                return ReadKillSetting();
            }
            catch { return false; }
        }

        /// <summary>
        /// Queues an elevated kill request on the thread pool. Returns immediately;
        /// outcome is written to agenthost.log when the Helper answers.
        /// </summary>
        public static void RequestElevatedKillAsync(int processId, string processName)
        {
            if (processId <= 0) return;
            lock (FlightGate)
            {
                if (!InFlight.Add(processId)) return; // already pending for this PID
            }
            string name = string.IsNullOrEmpty(processName) ? ("pid" + processId) : processName;
            Log("Process [" + name + "] required elevated privileges. Sent to AdminHelper (pid " + processId + ")...");
            Task.Run(() =>
            {
                string message;
                try
                {
                    bool ok = TryElevatedKill(processId, out message);
                    Log("Process [" + name + "] elevated kill -> " +
                        (ok ? "Success" : "Failed (" + message + ")"));
                }
                catch (Exception ex)
                {
                    Log("Process [" + name + "] elevated kill -> Failed (" + ex.Message + ")");
                }
                finally
                {
                    lock (FlightGate) InFlight.Remove(processId);
                }
            });
        }

        /// <summary>
        /// Synchronous elevated kill: fresh connection, token handshake, then a
        /// process.kill action. Only call from a background thread.
        /// </summary>
        public static bool TryElevatedKill(int processId, out string message)
        {
            string tokenPath = GetTokenPath();
            if (!File.Exists(tokenPath))
            {
                message = "Helper token missing";
                return false;
            }
            string token = File.ReadAllText(tokenPath).Trim();
            string requestId = Guid.NewGuid().ToString("N");

            // SECURITY-FIX2 N-03: fail closed when no trusted published pipe name exists.
            // Never connect to the guessable legacy name and hand it the token.
            string pipeName = ResolvePipeName();
            if (string.IsNullOrEmpty(pipeName))
            {
                message = "Helper pipe not published for this install (run register-helper-task.ps1)";
                Log("Elevated kill skipped: " + message);
                return false;
            }

            using (var client = new NamedPipeClientStream(
                ".", pipeName, PipeDirection.InOut, PipeOptions.None))
            {
                client.Connect(ConnectTimeoutMs);
                using (var writer = new StreamWriter(client, new UTF8Encoding(false), 1024, true) { AutoFlush = true })
                using (var reader = new StreamReader(client, new UTF8Encoding(false), true, 1024, true))
                {
                    writer.WriteLine("{\"type\":\"handshake\",\"token\":\"" + token + "\"}");
                    string auth = ReadLine(reader);
                    if (auth == null || auth.IndexOf("\"success\":true", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        message = "Helper authentication failed";
                        return false;
                    }

                    writer.WriteLine("{\"requestId\":\"" + requestId +
                                     "\",\"actionId\":\"process.kill\",\"target\":\"" +
                                     processId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\"}");
                    string reply = ReadLine(reader);
                    if (reply == null)
                    {
                        message = "Helper closed the connection";
                        return false;
                    }
                    bool ok = reply.IndexOf("\"success\":true", StringComparison.OrdinalIgnoreCase) >= 0;
                    message = ok
                        ? "Killed"
                        : ExtractField(reply, "message");
                    if (string.IsNullOrEmpty(message)) message = "Helper rejected the kill request";
                    return ok;
                }
            }
        }

        public static void Log(string text)
        {
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ClearWin", "logs");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") +
                              " [INFO] AdminHelperClient: " + text + Environment.NewLine;
                lock (FlightGate) File.AppendAllText(Path.Combine(dir, "agenthost.log"), line);
            }
            catch
            {
                // Logging must never affect the kill decision path.
            }
        }

        private static string GetTokenPath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ClearWin", "agenthost_helper.token");
        }

        /// <summary>Kill relay is on unless explicitly disabled (AdminViaHelper=0).</summary>
        private static bool ReadKillSetting()
        {
            try
            {
                string path = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ClearWin", "agenthost_settings.txt");
                if (!File.Exists(path)) return true;
                foreach (string line in File.ReadAllLines(path))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    if (line.Substring(0, eq) == "AdminViaHelper")
                        return line.Substring(eq + 1).Trim() == "1";
                }
            }
            catch { }
            return true;
        }

        private static string ReadLine(StreamReader reader)
        {
            try
            {
                var task = reader.ReadLineAsync();
                if (task.Wait(ReadTimeoutMs)) return task.Result;
            }
            catch (AggregateException) { }
            catch (ObjectDisposedException) { }
            return null;
        }

        private static string ExtractField(string json, string key)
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
                        else sb.Append(next);
                    }
                    else if (c == '"') return sb.ToString();
                    else sb.Append(c);
                }
                return "";
            }
            catch { return ""; }
        }
    }
}
