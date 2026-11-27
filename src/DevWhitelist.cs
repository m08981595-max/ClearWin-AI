using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ClearWin.Background
{
    /// <summary>
    /// Shared developer-process whitelist. Compiled into both ClearWin.exe and
    /// ClearWin.Background.dll from the same source file. The JSON file is read
    /// once on first use and only rewritten when the enable toggle changes.
    /// </summary>
    public static class DevWhitelist
    {
        private static readonly string[] DefaultNames =
        {
            "WorkBuddyAI", "opencode-cli", "Code", "devenv", "AgentHost", "ClearWin"
        };

        private static readonly object Gate = new object();
        private static HashSet<string> _names;
        private static bool _enabled;
        private static string _path;

        static DevWhitelist()
        {
            Reload();
        }

        public static string FilePath
        {
            get
            {
                if (_path != null) return _path;
                string runDir = AppDomain.CurrentDomain.BaseDirectory;
                string candidate = Path.Combine(runDir, "ProcessWhitelist.json");
                try
                {
                    string probe = Path.Combine(runDir, ".write_probe.tmp");
                    File.WriteAllText(probe, "1");
                    File.Delete(probe);
                    _path = candidate;
                }
                catch
                {
                    string appData = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "ClearWin");
                    if (!Directory.Exists(appData)) Directory.CreateDirectory(appData);
                    _path = Path.Combine(appData, "ProcessWhitelist.json");
                }
                return _path;
            }
        }

        public static bool Enabled
        {
            get { lock (Gate) return _enabled; }
        }

        public static int Count
        {
            get { lock (Gate) return _names.Count; }
        }

        public static void Reload()
        {
            lock (Gate)
            {
                _names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _enabled = true;
                string path = FilePath;
                try
                {
                    if (!File.Exists(path))
                    {
                        foreach (string n in DefaultNames) _names.Add(n);
                        SaveLocked();
                        return;
                    }

                    string json = File.ReadAllText(path);
                    int enabledAt = json.IndexOf("\"enabled\"", StringComparison.OrdinalIgnoreCase);
                    if (enabledAt >= 0)
                    {
                        int colon = json.IndexOf(':', enabledAt);
                        if (colon >= 0)
                        {
                            int trueAt = json.IndexOf("true", colon, StringComparison.OrdinalIgnoreCase);
                            int falseAt = json.IndexOf("false", colon, StringComparison.OrdinalIgnoreCase);
                            if (falseAt >= 0 && (trueAt < 0 || falseAt < trueAt)) _enabled = false;
                        }
                    }

                    int namesAt = json.IndexOf("\"names\"", StringComparison.OrdinalIgnoreCase);
                    int open = namesAt >= 0 ? json.IndexOf('[', namesAt) : -1;
                    int close = open >= 0 ? json.IndexOf(']', open) : -1;
                    if (open >= 0 && close > open)
                    {
                        string block = json.Substring(open + 1, close - open - 1);
                        int i = 0;
                        while (i < block.Length)
                        {
                            int q1 = block.IndexOf('"', i);
                            if (q1 < 0) break;
                            int q2 = block.IndexOf('"', q1 + 1);
                            if (q2 < 0) break;
                            string name = block.Substring(q1 + 1, q2 - q1 - 1).Trim();
                            if (name.Length > 0) _names.Add(name);
                            i = q2 + 1;
                        }
                    }

                    if (_names.Count == 0)
                    {
                        foreach (string n in DefaultNames) _names.Add(n);
                        SaveLocked();
                    }
                }
                catch
                {
                    _names.Clear();
                    foreach (string n in DefaultNames) _names.Add(n);
                }
            }
        }

        public static void SetEnabled(bool value)
        {
            lock (Gate)
            {
                _enabled = value;
                SaveLocked();
            }
        }

        public static bool IsWhitelisted(string processName)
        {
            if (string.IsNullOrEmpty(processName)) return false;
            lock (Gate)
            {
                return _enabled && _names.Contains(processName);
            }
        }

        public static void LogBypass(string processName)
        {
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ClearWin", "logs");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") +
                              " [INFO] DevWhitelist: Bypassed [" + processName + "] - Whitelisted" +
                              Environment.NewLine;
                lock (Gate) File.AppendAllText(Path.Combine(dir, "agenthost.log"), line);
            }
            catch
            {
                // Logging must never affect the kill decision path.
            }
        }

        private static void SaveLocked()
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("{");
                sb.AppendLine("  \"enabled\": " + (_enabled ? "true" : "false") + ",");
                sb.AppendLine("  \"names\": [");
                int i = 0;
                foreach (string name in _names)
                {
                    sb.Append("    \"").Append(name).Append('"');
                    if (++i < _names.Count) sb.Append(',');
                    sb.AppendLine();
                }
                sb.AppendLine("  ]");
                sb.AppendLine("}");
                File.WriteAllText(FilePath, sb.ToString(), Encoding.UTF8);
            }
            catch
            {
                // The in-memory list still protects the current process.
            }
        }
    }
}
