using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using ClearWin.Background;
using Microsoft.Win32;

namespace ClearWin.Tray
{
    internal static class Program
    {
        private const string AppName = "AgentHost AI";
        private const string StartupKeyName = "ClearWinAgent";

        private static AgentHost _host;
        private static NotifyIcon _tray;
        private static Icon _iconRunning;
        private static Icon _iconPaused;
        private static ToolStripMenuItem _header;
        private static ToolStripMenuItem _adminItem;
        private static ToolStripMenuItem _startupItem;
        private static ToolStripMenuItem _pauseItem;
        private static ToolStripMenuItem _whitelistItem;
        private static Timer _uiTimer;
        private static string _settingsPath;
        private static string _clearWinExe;
        private static bool _adminConnected;
        private static bool _adminRevertRequested;
        private static string _adminStatusMessage;
        // SECURITY-FIX2 N-01: the legacy fixed pipe name is retained ONLY as a documented
        // API-compat reference constant (historical value used by pre-F-10 installs/tooling).
        // It must NEVER be used to connect or to send the admin token: register-helper-task.ps1
        // now publishes a per-install RANDOM name (ClearWinAgentHost_<20hex>) to
        // %LOCALAPPDATA%\ClearWin\agenthost_helper.pipe, and any same-user process can squat
        // the fixed name and harvest the token automatically at every logon (Run key).
        private const string LegacyHelperPipeName = "ClearWinAgentHost"; // API compat reference only — do NOT connect to this
        private static bool _helperPipeMissingLogged;

        // SECURITY-FIX2 N-01: resolve the helper pipe name the SAME way the app does — read the
        // trusted published registration file (same source of truth as AdminHelperClient in
        // src/HelperIpc.cs and register-helper-task.ps1). Returns null when the file is
        // missing/unreadable/malformed; callers must then skip admin-via-helper entirely
        // (fail-closed) and NEVER fall back to the legacy constant for connect + token send.
        private static string ResolvePublishedHelperPipeName()
        {
            try
            {
                string pipePath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ClearWin", "agenthost_helper.pipe");
                if (!File.Exists(pipePath)) return null;
                string name = File.ReadAllText(pipePath).Trim();
                if (string.IsNullOrEmpty(name) || name.Length > 64) return null;
                // Sanity: only pipe-name-safe characters, and never the squat-prone legacy value.
                foreach (char c in name)
                {
                    if (!char.IsLetterOrDigit(c) && c != '_') return null;
                }
                if (string.Equals(name, LegacyHelperPipeName, StringComparison.OrdinalIgnoreCase)) return null;
                return name;
            }
            catch
            {
                return null;
            }
        }

        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                if (e.Name == null || !e.Name.StartsWith("ClearWin,", StringComparison.OrdinalIgnoreCase))
                    return null;
                string parentExe = Path.GetFullPath(Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory, "..", "ClearWin.exe"));
                return File.Exists(parentExe) ? Assembly.LoadFrom(parentExe) : null;
            };

            _settingsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ClearWin", "agenthost_settings.txt");
            _clearWinExe = Path.GetFullPath(Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory, "..", "ClearWin.exe"));

            _iconRunning = MakeIcon(Color.FromArgb(90, 200, 255));
            _iconPaused = MakeIcon(Color.FromArgb(120, 120, 120));

            _host = new AgentHost();
            _host.SetFrameProvider(() => new AgentHost.FrameSample
            {
                Fps = _host.CurrentFps,
                Stability = _host.CurrentFps > 0 ? 100 : 0,
                Ram = _host.CurrentRamMb,
                Reliable = _host.CurrentFps > 0
            });
            _host.Start();

            _tray = new NotifyIcon
            {
                Icon = _iconRunning,
                Visible = true,
                Text = AppName + " - Running",
                ContextMenuStrip = BuildMenu()
            };
            _tray.DoubleClick += (s, e) => OpenControlPanel();

            _uiTimer = new Timer { Interval = 1000 };
            _uiTimer.Tick += (s, e) => RefreshTray();
            _uiTimer.Start();

            if (_adminItem != null && _adminItem.Checked) TryConnectHelperAsync(false, false);

            Application.ApplicationExit += (s, e) => Cleanup();
            Application.Run(new ApplicationContext());
        }

        private static ContextMenuStrip BuildMenu()
        {
            var menu = new ContextMenuStrip();
            menu.BackColor = Color.FromArgb(28, 31, 36);
            menu.ForeColor = Color.White;

            _header = new ToolStripMenuItem(AppName + " - Active in Background")
            {
                Enabled = false,
                ForeColor = Color.FromArgb(120, 220, 150)
            };
            menu.Items.Add(_header);
            menu.Items.Add(new ToolStripSeparator());

            var open = new ToolStripMenuItem("Open Control Panel (MainWindow)");
            open.Click += (s, e) => OpenControlPanel();
            menu.Items.Add(open);

            menu.Items.Add(new ToolStripSeparator());

            _adminItem = new ToolStripMenuItem("Run as Admin via Helper")
            {
                CheckOnClick = false,
                Checked = LoadSetting("AdminViaHelper", true)
            };
            _adminItem.Click += (s, e) =>
            {
                bool turningOn = !_adminItem.Checked;
                if (!turningOn)
                {
                    _adminConnected = false;
                    _adminItem.Checked = false;
                    SaveSetting("AdminViaHelper", false);
                    RefreshTray();
                    return;
                }
                _adminItem.Checked = true;
                RefreshTray();
                TryConnectHelperAsync(true, true);
            };
            menu.Items.Add(_adminItem);

            _startupItem = new ToolStripMenuItem("Run at Windows Startup")
            {
                CheckOnClick = false,
                Checked = IsStartupEnabled()
            };
            _startupItem.Click += (s, e) =>
            {
                _startupItem.Checked = !_startupItem.Checked;
                ApplyStartup(_startupItem.Checked);
                SaveSetting("RunAtStartup", _startupItem.Checked);
            };
            menu.Items.Add(_startupItem);

            _pauseItem = new ToolStripMenuItem("Pause / Resume");
            _pauseItem.Click += (s, e) => TogglePause();
            menu.Items.Add(_pauseItem);

            _whitelistItem = new ToolStripMenuItem("Developer Whitelist")
            {
                CheckOnClick = false,
                Checked = DevWhitelist.Enabled
            };
            _whitelistItem.Click += (s, e) =>
            {
                _whitelistItem.Checked = !_whitelistItem.Checked;
                DevWhitelist.SetEnabled(_whitelistItem.Checked);
            };
            menu.Items.Add(_whitelistItem);

            menu.Items.Add(new ToolStripSeparator());

            var exit = new ToolStripMenuItem("Exit");
            exit.ForeColor = Color.FromArgb(220, 120, 110);
            exit.Click += (s, e) => Application.ExitThread();
            menu.Items.Add(exit);

            RefreshTray();
            return menu;
        }

        private static void TogglePause()
        {
            if (_host.IsPaused) _host.Resume();
            else _host.Pause();
            RefreshTray();
        }

        private static void RefreshTray()
        {
            if (_tray == null || _host == null) return;
            bool paused = _host.IsPaused;
            double fps = _host.CurrentFps;
            double ram = _host.CurrentRamMb;
            _tray.Icon = paused ? _iconPaused : _iconRunning;
            _tray.Text = paused
                ? AppName + " - Paused"
                : AppName + " - FPS:" + fps.ToString("0") + " RAM:" + ram.ToString("0") + "MB";
            if (_header != null)
            {
                _header.Text = AppName + " - " + (paused ? "متوقف مؤقتًا" : "نشط في الخلفية") +
                               " | FPS " + fps.ToString("0") + " | RAM " + ram.ToString("0") + " MB";
                _header.ForeColor = paused ? Color.Gray : Color.FromArgb(120, 220, 150);
            }
            if (_pauseItem != null) _pauseItem.Text = paused ? "Resume" : "Pause / Resume";
            if (_adminRevertRequested)
            {
                _adminRevertRequested = false;
                if (_adminItem != null) _adminItem.Checked = false;
                _adminConnected = false;
                SaveSetting("AdminViaHelper", false);
                MessageBox.Show("Admin Helper could not be reached: " + _adminStatusMessage,
                                AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            if (_adminItem != null)
                _adminItem.Text = "Run as Admin via Helper - " +
                                  (_adminItem.Checked
                                      ? (_adminConnected ? "Connected" : "Connecting/Unavailable")
                                      : "Off");
            if (_startupItem != null)
                _startupItem.Text = "Run at Windows Startup - " + (IsStartupEnabled() ? "On" : "Off");
        }

        private static void OpenControlPanel()
        {
            try
            {
                if (!File.Exists(_clearWinExe))
                {
                    MessageBox.Show("ClearWin.exe not found: " + _clearWinExe, AppName,
                                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                Process.Start(new ProcessStartInfo(_clearWinExe) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static void TryConnectHelperAsync(bool persistOnSuccess, bool showFailure)
        {
            Task.Run(() =>
            {
                bool ok = false;
                string message = "Helper unavailable";
                try
                {
                    // SECURITY-FIX2 N-01: the pipe name MUST come from the trusted published
                    // registration file. If it is missing/unreadable, skip admin-via-helper
                    // entirely (fail-closed, logged once) — never connect to the legacy fixed
                    // name and never send the token to a pipe whose identity is unverified.
                    string pipeName = ResolvePublishedHelperPipeName();
                    if (pipeName == null)
                    {
                        message = "Helper pipe registration missing (agenthost_helper.pipe); admin-via-helper disabled fail-closed (no legacy fallback).";
                        if (!_helperPipeMissingLogged)
                        {
                            _helperPipeMissingLogged = true;
                            WriteHostLog("SECURITY-FIX2 N-01: " + message);
                        }
                    }
                    else
                    {
                        string tokenPath = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            "ClearWin", "agenthost_helper.token");
                        if (!File.Exists(tokenPath))
                        {
                            message = "Helper token missing";
                        }
                        else
                        {
                            string token = File.ReadAllText(tokenPath).Trim();
                            using (var client = new NamedPipeClientStream(
                                ".", pipeName, PipeDirection.InOut, PipeOptions.None))
                            {
                                client.Connect(3000);
                                using (var writer = new StreamWriter(client, new UTF8Encoding(false), 1024, true) { AutoFlush = true })
                                using (var reader = new StreamReader(client, new UTF8Encoding(false), true, 1024, true))
                                {
                                    writer.WriteLine("{\"type\":\"handshake\",\"token\":\"" + token + "\"}");
                                    string auth = reader.ReadLine();
                                    if (auth != null && auth.IndexOf("\"success\":true", StringComparison.OrdinalIgnoreCase) >= 0)
                                    {
                                        string requestId = Guid.NewGuid().ToString("N");
                                        writer.WriteLine("{\"requestId\":\"" + requestId + "\",\"actionId\":\"ping\"}");
                                        string ping = reader.ReadLine();
                                        ok = ping != null &&
                                             ping.IndexOf("\"success\":true", StringComparison.OrdinalIgnoreCase) >= 0;
                                        message = ok ? "Connected" : "Helper rejected ping";
                                    }
                                    else
                                    {
                                        message = "Helper authentication failed";
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    message = ex.Message;
                }

                _adminConnected = ok;
                _adminStatusMessage = message;
                WriteHostLog("AdminHelper connect: " + (ok ? "OK" : "FAILED") + " - " + message);
                if (persistOnSuccess)
                {
                    if (ok) SaveSetting("AdminViaHelper", true);
                    else if (showFailure) _adminRevertRequested = true;
                }
            });
        }

        private static bool IsStartupEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", false))
                {
                    if (key == null) return false;
                    return !string.IsNullOrEmpty(key.GetValue(StartupKeyName) as string);
                }
            }
            catch { return false; }
        }

        private static void ApplyStartup(bool enabled)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key == null) return;
                    if (enabled)
                        key.SetValue(StartupKeyName, "\"" + Application.ExecutablePath + "\"");
                    else
                        key.DeleteValue(StartupKeyName, false);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("Startup setting could not be changed: " + ex.Message,
                                AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static bool LoadSetting(string key, bool fallback)
        {
            try
            {
                if (!File.Exists(_settingsPath)) return fallback;
                foreach (string line in File.ReadAllLines(_settingsPath))
                {
                    string[] parts = line.Split('=');
                    if (parts.Length == 2 && parts[0] == key)
                        return string.Equals(parts[1], "1", StringComparison.Ordinal);
                }
            }
            catch { }
            return fallback;
        }

        private static void SaveSetting(string key, bool value)
        {
            try
            {
                string dir = Path.GetDirectoryName(_settingsPath);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var lines = File.Exists(_settingsPath)
                    ? new System.Collections.Generic.List<string>(File.ReadAllLines(_settingsPath))
                    : new System.Collections.Generic.List<string>();
                lines.RemoveAll(l => l.StartsWith(key + "=", StringComparison.Ordinal));
                lines.Add(key + "=" + (value ? "1" : "0"));
                File.WriteAllLines(_settingsPath, lines);
            }
            catch { }
        }

        private static Icon MakeIcon(Color color)
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var pen = new Pen(color, 2))
                    {
                        g.DrawEllipse(pen, 6, 6, 20, 20);
                        g.DrawEllipse(pen, 10, 8, 12, 16);
                        g.DrawEllipse(pen, 8, 10, 16, 12);
                    }
                    using (var brush = new SolidBrush(color))
                        g.FillEllipse(brush, 14, 14, 4, 4);
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        private static void WriteHostLog(string message)
        {
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ClearWin", "logs");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "agenthost.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") +
                    " [INFO] TrayHost: " + message + Environment.NewLine);
            }
            catch { }
        }

        private static void Cleanup()
        {
            if (_uiTimer != null) { _uiTimer.Stop(); _uiTimer.Dispose(); _uiTimer = null; }
            if (_host != null) { _host.Dispose(); _host = null; }
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
        }
    }
}
