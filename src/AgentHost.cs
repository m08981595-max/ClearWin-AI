extern alias clearwin;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace ClearWin.Background
{
    /// <summary>
    /// UI-independent heartbeat for SmartAgent. This is the first step towards a
    /// tray-only AgentHost: the tick loop no longer needs DispatcherTimer or any
    /// WPF control, but the existing MainWindow can still drive it if wanted.
    /// </summary>
    public sealed class AgentHost : IDisposable
    {
        public struct FrameSample
        {
            public double Fps;
            public double Fps1Low;
            public double Fps01Low;
            public double Stability;
            public double Jitter;
            public double FrameMs;
            public double Cpu;
            public double Ram;
            public double Gpu;
            public double Temp;
            public bool IsGame;
            public bool Reliable;
        }

        private readonly clearwin::ClearWin.SmartAgent _agent;
        private Timer _timer;
        private int _started;
        private int _paused;
        private int _busy;
        private int _defaultIntervalMs;
        private long _tickCount;
        private Func<FrameSample> _frameProvider;

        public AgentHost()
        {
            DevWhitelist.Reload();
            _agent = clearwin::ClearWin.SmartAgent.Instance ??
                     (clearwin::ClearWin.SmartAgent.Instance = new clearwin::ClearWin.SmartAgent());
        }

        public bool IsRunning { get { return Volatile.Read(ref _started) == 1; } }

        public bool IsPaused
        {
            get { return Volatile.Read(ref _paused) == 1 || _agent.IsPaused; }
        }

        public long TickCount { get { return Interlocked.Read(ref _tickCount); } }

        public int CurrentIntervalMs { get { return GetIntervalMs(); } }

        public string Status
        {
            get
            {
                if (!IsRunning) return "Stopped";
                if (IsPaused) return "Paused";
                return "Active in Background";
            }
        }

        public double CurrentFps
        {
            get
            {
                try
                {
                    return _agent.CurrentState != null ? _agent.CurrentState.Fps : 0;
                }
                catch { return 0; }
            }
        }

        public double CurrentRamMb
        {
            get
            {
                try { return Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0); }
                catch { return 0; }
            }
        }

        public void SetFrameProvider(Func<FrameSample> provider)
        {
            _frameProvider = provider;
        }

        public void Start(int intervalMs = 500)
        {
            if (Interlocked.Exchange(ref _started, 1) == 1) return;
            _defaultIntervalMs = intervalMs > 0 ? intervalMs : 500;
            _timer = new Timer(OnTimer, null, _defaultIntervalMs, Timeout.Infinite);
            Log("AgentHost", "Background agent loop started at " + _defaultIntervalMs + "ms.");
        }

        public void Stop()
        {
            if (Interlocked.Exchange(ref _started, 0) == 0) return;
            Timer old = Interlocked.Exchange(ref _timer, null);
            if (old != null) old.Dispose();
            Log("AgentHost", "Background agent loop stopped.");
        }

        public void Pause()
        {
            if (!IsRunning) return;
            Volatile.Write(ref _paused, 1);
            _agent.PauseAgent(int.MaxValue);
            Log("AgentHost", "Agent paused by host.");
        }

        public void Resume()
        {
            Volatile.Write(ref _paused, 0);
            _agent.ResumeAgent();
            Log("AgentHost", "Agent resumed by host.");
            Reschedule();
        }

        private int GetIntervalMs()
        {
            int recommended = _agent.RecommendedTickMs;
            return recommended > 0 ? recommended : (_defaultIntervalMs > 0 ? _defaultIntervalMs : 500);
        }

        private void Reschedule()
        {
            if (Volatile.Read(ref _started) != 1) return;
            Timer timer = Volatile.Read(ref _timer);
            if (timer != null) timer.Change(GetIntervalMs(), Timeout.Infinite);
        }

        private void OnTimer(object state)
        {
            if (Volatile.Read(ref _started) != 1) return;

            if (IsPaused)
            {
                Reschedule();
                return;
            }

            if (Interlocked.CompareExchange(ref _busy, 1, 0) == 1)
            {
                Reschedule();
                return;
            }

            Task.Run(() =>
            {
                try
                {
                    FrameSample frame = ReadFrame();
                    _agent.SetFrameData(frame.Fps, frame.Fps1Low, frame.Fps01Low,
                                        frame.Stability, frame.Jitter, frame.FrameMs, frame.Reliable);
                    _agent.FeedFpsStabilizer(frame.Fps, frame.FrameMs, frame.Fps1Low,
                                             frame.Cpu, frame.Ram, frame.Gpu, frame.Temp,
                                             frame.IsGame, frame.Reliable);
                    _agent.Tick();
                    Interlocked.Increment(ref _tickCount);
                }
                catch (Exception ex)
                {
                    LogError("AgentHost.Tick", ex);
                }
                finally
                {
                    Interlocked.Exchange(ref _busy, 0);
                    Reschedule();
                }
            });
        }

        private FrameSample ReadFrame()
        {
            FrameSample frame = new FrameSample();
            Func<FrameSample> provider = Volatile.Read(ref _frameProvider);
            if (provider != null)
            {
                try { frame = provider(); }
                catch (Exception ex) { LogError("AgentHost.FrameProvider", ex); }
            }
            return frame;
        }

        private static readonly object LogLock = new object();

        private static string LogPath
        {
            get
            {
                string dir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ClearWin", "logs");
                return System.IO.Path.Combine(dir, "agenthost.log");
            }
        }

        private static void Log(string tag, string message)
        {
            WriteLog("INFO", tag, message);
        }

        private static void LogError(string tag, Exception ex)
        {
            WriteLog("ERROR", tag, ex == null ? "<null>" : ex.ToString());
        }

        private static void WriteLog(string level, string tag, string message)
        {
            try
            {
                string path = LogPath;
                string dir = System.IO.Path.GetDirectoryName(path);
                if (!System.IO.Directory.Exists(dir)) System.IO.Directory.CreateDirectory(dir);
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") +
                              " [" + level + "] " + tag + ": " + message + Environment.NewLine;
                lock (LogLock) System.IO.File.AppendAllText(path, line);
            }
            catch
            {
                // Logging must never stop the agent loop.
            }
        }

        public void Dispose()
        {
            Stop();
            _frameProvider = null;
        }
    }
}
