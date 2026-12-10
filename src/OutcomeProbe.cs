using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ClearWin
{
    // =====================================================================
    // OutcomeProbe — measured ground truth for the learning loop.
    //
    // WHY THIS EXISTS
    // The existing outcome path in SmartAgent (PendingOutcomeBatch /
    // EvaluatePendingBatches) scores an action from a raw before/after
    // delta on three metrics (temperature, RAM, FPS), credits the result
    // across a whole batch of actions using hand-written ACTION_MAGNITUDES,
    // and keeps the reward in in-memory dictionaries only. That is not
    // usable as training data:
    //   1. No control window. A RAM drop can be an app closing on its own,
    //      and nothing in the measurement separates that from the action.
    //   2. Nothing is persisted, so no offline training can ever read it.
    //   3. Three metrics is too narrow to describe what the actions do.
    //   4. Batch-level attribution mixes several actions into one reward.
    //
    // This probe records, per action, a real pre window and a real post
    // window on ten metrics, and separately records CONTROL windows in which
    // no action is executed. Controls are what turn a delta into evidence:
    // the reward subtracts the median natural drift observed in recent
    // controls, so an action that "improved" a metric that was drifting that
    // way anyway scores zero.
    //
    // Everything is written to %LOCALAPPDATA%\ClearWin\outcomes\outcomes.jsonl
    // (redirected by TestSandbox under test). Nothing here changes what the
    // agent DOES — it only observes. That is deliberate: the probe must be
    // safe to enable before any policy changes.
    //
    // The math (Median, BuildBaseline, BuildRecord) is pure and static so it
    // can be unit-tested without waiting on wall-clock windows.
    // =====================================================================
    public static class OutcomeProbe
    {
        // -----------------------------------------------------------------
        // Metric layout. One meaning per index; MetricNames is the order the
        // trainer and the C# engine must agree on.
        // -----------------------------------------------------------------
        public const int M_AVAIL_RAM_MB = 0;
        public const int M_COMMIT_PCT = 1;
        public const int M_PAGE_FAULTS = 2;
        public const int M_CPU_PCT = 3;
        public const int M_DPC_PCT = 4;
        public const int M_ISR_PCT = 5;
        public const int M_DISK_QUEUE = 6;
        public const int M_CTX_SWITCHES = 7;
        public const int M_FRAME_MS = 8;
        public const int M_CPU_TEMP_C = 9;
        public const int METRIC_COUNT = 10;

        public static readonly string[] MetricNames = new string[]
        {
            "avail_ram_mb", "commit_pct", "page_faults_per_sec", "cpu_pct",
            "dpc_pct", "isr_pct", "disk_queue_length", "ctx_switches_per_sec",
            "frame_time_ms", "cpu_temp_c"
        };

        // +1 = higher is better, -1 = lower is better.
        private static readonly int[] MetricDirection = new int[]
        {
            +1, // available RAM: more is better
            -1, // commit charge: less is better
            -1, // page faults: fewer is better
            -1, // CPU load: less is better
            -1, // DPC time: less is better
            -1, // ISR time: less is better
            -1, // disk queue: shorter is better
            -1, // context switches: fewer is better
            -1, // frame time: lower is better
            -1  // CPU temperature: lower is better
        };

        // The delta that counts as a full unit of improvement. Chosen from
        // the scale of each metric on a real desktop, not tuned to any
        // particular action.
        //
        // CHANGED 2026-12-10 (post A4): page_faults_per_sec was 500.0, but
        // observed delta stdev was ~2000/sec (4 scale units), so one metric
        // with weight 0.08 swung the whole reward by ~0.32 (67% of noise).
        // Rescaled to 2000.0 so one scale unit = observed stdev.
        //
        // DPC and ISR are set to 0 weight below - they are dead on this
        // hardware (always 0.0), but keeping their scale entries preserves
        // array alignment with MetricNames.
        private static readonly double[] MetricScale = new double[]
        {
            512.0,   // MB of available RAM
            5.0,     // percentage points of commit charge
            2000.0,  // page faults / sec  (was 500.0)
            10.0,    // percentage points of CPU
            2.0,     // percentage points of DPC (dead, weight 0)
            2.0,     // percentage points of ISR (dead, weight 0)
            2.0,     // queued I/O operations
            5000.0,  // context switches / sec
            4.0,     // milliseconds of frame time
            5.0      // degrees Celsius
        };

        // Weights sum to 1.0 over the metrics that are actually available in
        // a window; BuildRecord renormalises when a metric is missing.
        //
        // CHANGED 2026-12-10 (post A4): DPC and ISR weights set to 0.0.
        // On this hardware they are constant 0.0 in all 15 control windows.
        // Keeping them at 0.16 combined weight silently inflated whatever was
        // left. A metric with weight 0 contributes nothing to reward and
        // nothing to weightSum, so it is effectively dropped.
        private static readonly double[] MetricWeight = new double[]
        {
            0.22, // available RAM
            0.12, // commit charge
            0.08, // page faults
            0.14, // CPU
            0.00, // DPC (dead on this hardware)
            0.00, // ISR (dead on this hardware)
            0.10, // disk queue
            0.08, // context switches
            0.06, // frame time
            0.04  // temperature
        };

        private const int SAMPLE_INTERVAL_MS = 500;
        private const int DEFAULT_PRE_MS = 15000;
        private const int DEFAULT_POST_MS = 30000;
        // A pre window too short to hold this many samples cannot produce a
        // stable median, so it is refused outright rather than measured badly.
        private const int MIN_PRE_SAMPLES = 5;
        private const int MAX_SAMPLES_PER_PHASE = 400;
        private const int BASELINE_CONTROL_COUNT = 15;
        private const long MAX_FILE_BYTES = 5L * 1024 * 1024;

        // -----------------------------------------------------------------
        // Snapshot
        // -----------------------------------------------------------------
        public struct MetricSnapshot
        {
            public double[] V;          // METRIC_COUNT entries
            public bool[] Has;          // metric available in this sample
            public DateTime Utc;

            public static MetricSnapshot Empty()
            {
                var s = new MetricSnapshot();
                s.V = new double[METRIC_COUNT];
                s.Has = new bool[METRIC_COUNT];
                s.Utc = DateTime.UtcNow;
                return s;
            }
        }

        // -----------------------------------------------------------------
        // Record
        // -----------------------------------------------------------------
        public sealed class OutcomeRecord
        {
            public string Id;
            public string Kind;        // "action" | "control"
            public string Action;
            public string DecisionId;
            public DateTime StartUtc;
            public int PreSamples;
            public int PostSamples;

            public double[] Pre = new double[METRIC_COUNT];
            public double[] Post = new double[METRIC_COUNT];
            public bool[] Has = new bool[METRIC_COUNT];

            /// <summary>Raw good-direction delta per metric, in scale units.</summary>
            public double[] RawDelta = new double[METRIC_COUNT];
            /// <summary>Natural drift from recent controls, same units.</summary>
            public double[] Drift = new double[METRIC_COUNT];
            /// <summary>RawDelta minus Drift. This is what the action is credited with.</summary>
            public double[] Adjusted = new double[METRIC_COUNT];

            public double Reward;
            public double Confidence;
            public int ControlCount;
            public string Note;

            public string ToJson()
            {
                var sb = new StringBuilder(512);
                sb.Append("{");
                sb.Append("\"id\":\"").Append(Esc(Id)).Append("\",");
                sb.Append("\"kind\":\"").Append(Esc(Kind)).Append("\",");
                sb.Append("\"action\":\"").Append(Esc(Action)).Append("\",");
                sb.Append("\"decision_id\":\"").Append(Esc(DecisionId)).Append("\",");
                sb.Append("\"start_utc\":\"").Append(StartUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)).Append("\",");
                sb.Append("\"pre_samples\":").Append(PreSamples).Append(",");
                sb.Append("\"post_samples\":").Append(PostSamples).Append(",");
                sb.Append("\"control_count\":").Append(ControlCount).Append(",");
                sb.Append("\"reward\":").Append(Num(Reward)).Append(",");
                sb.Append("\"confidence\":").Append(Num(Confidence)).Append(",");
                sb.Append("\"metric_order\":\"").Append(string.Join(",", MetricNames)).Append("\",");
                sb.Append("\"pre\":").Append(Arr(Pre, Has)).Append(",");
                sb.Append("\"post\":").Append(Arr(Post, Has)).Append(",");
                sb.Append("\"raw_delta\":").Append(Arr(RawDelta, Has)).Append(",");
                sb.Append("\"drift\":").Append(Arr(Drift, Has)).Append(",");
                sb.Append("\"adjusted\":").Append(Arr(Adjusted, Has)).Append(",");
                sb.Append("\"note\":\"").Append(Esc(Note)).Append("\"");
                sb.Append("}");
                return sb.ToString();
            }

            private static string Arr(double[] a, bool[] has)
            {
                var sb = new StringBuilder(128);
                sb.Append("[");
                for (int i = 0; i < a.Length; i++)
                {
                    if (i > 0) sb.Append(",");
                    sb.Append(has != null && has[i] ? Num(a[i]) : "null");
                }
                sb.Append("]");
                return sb.ToString();
            }

            private static string Num(double d)
            {
                if (double.IsNaN(d) || double.IsInfinity(d)) return "0";
                return d.ToString("F4", CultureInfo.InvariantCulture);
            }

            private static string Esc(string s)
            {
                if (string.IsNullOrEmpty(s)) return "";
                return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
            }
        }

        // -----------------------------------------------------------------
        // Drift baseline built from control windows.
        // -----------------------------------------------------------------
        public sealed class DriftBaseline
        {
            public double[] Drift = new double[METRIC_COUNT];
            public bool[] Has = new bool[METRIC_COUNT];
            public int ControlCount;
        }

        // =================================================================
        // Pure math — unit-tested without waiting on real windows.
        // =================================================================

        public static double Median(List<double> values)
        {
            if (values == null || values.Count == 0) return 0.0;
            var copy = new List<double>(values);
            copy.Sort();
            int n = copy.Count;
            if ((n & 1) == 1) return copy[n / 2];
            return 0.5 * (copy[n / 2 - 1] + copy[n / 2]);
        }

        /// <summary>
        /// Collapses a phase's samples into one value per metric using the
        /// median. The median is used rather than the mean because a single
        /// scheduler spike or a one-off GC pause would otherwise dominate a
        /// 15-second window.
        /// </summary>
        public static void Collapse(List<MetricSnapshot> samples, double[] into, bool[] has)
        {
            if (samples == null || samples.Count == 0) return;
            var buf = new List<double>(samples.Count);
            for (int m = 0; m < METRIC_COUNT; m++)
            {
                buf.Clear();
                for (int i = 0; i < samples.Count; i++)
                {
                    if (samples[i].Has != null && samples[i].Has[m]) buf.Add(samples[i].V[m]);
                }
                if (buf.Count == 0) continue;
                into[m] = Median(buf);
                has[m] = true;
            }
        }

        /// <summary>
        /// Natural drift per metric = median over recent CONTROL windows of
        /// the good-direction delta. Only controls count: an action window
        /// measures the action plus the drift, and including it here would
        /// subtract the effect we are trying to measure.
        /// </summary>
        public static DriftBaseline BuildBaseline(List<OutcomeRecord> controls)
        {
            var b = new DriftBaseline();
            if (controls == null || controls.Count == 0) return b;

            var buf = new List<double>(controls.Count);
            for (int m = 0; m < METRIC_COUNT; m++)
            {
                buf.Clear();
                for (int i = 0; i < controls.Count; i++)
                {
                    var c = controls[i];
                    if (c == null || c.Kind != "control" || !c.Has[m]) continue;
                    buf.Add(c.RawDelta[m]);
                }
                if (buf.Count < 3) continue; // too few controls to call it a baseline
                b.Drift[m] = Median(buf);
                b.Has[m] = true;
            }
            b.ControlCount = controls.Count;
            return b;
        }

        /// <summary>
        /// Builds a record from two sample phases and a drift baseline.
        /// Reward is the weight-normalised sum of the drift-adjusted deltas,
        /// clipped to [-1, 1].
        /// </summary>
        public static OutcomeRecord BuildRecord(string kind, string action, string decisionId,
            List<MetricSnapshot> pre, List<MetricSnapshot> post, DriftBaseline baseline)
        {
            var r = new OutcomeRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                Kind = string.IsNullOrEmpty(kind) ? "action" : kind,
                Action = action ?? "",
                DecisionId = decisionId ?? "",
                StartUtc = pre != null && pre.Count > 0 ? pre[0].Utc : DateTime.UtcNow,
                PreSamples = pre != null ? pre.Count : 0,
                PostSamples = post != null ? post.Count : 0,
                ControlCount = baseline != null ? baseline.ControlCount : 0
            };

            Collapse(pre, r.Pre, r.Has);
            Collapse(post, r.Post, r.Has);

            double weightSum = 0.0;
            double reward = 0.0;
            int driftMetrics = 0;

            for (int m = 0; m < METRIC_COUNT; m++)
            {
                if (!r.Has[m]) continue;

                double raw = MetricDirection[m] * (r.Post[m] - r.Pre[m]) / MetricScale[m];
                r.RawDelta[m] = raw;

                if (baseline != null && baseline.Has[m])
                {
                    r.Drift[m] = baseline.Drift[m];
                    driftMetrics++;
                }
                else
                {
                    r.Drift[m] = 0.0;
                }

                r.Adjusted[m] = raw - r.Drift[m];
                reward += MetricWeight[m] * r.Adjusted[m];
                weightSum += MetricWeight[m];
            }

            if (weightSum > 0) reward /= weightSum;
            if (reward > 1.0) reward = 1.0;
            if (reward < -1.0) reward = -1.0;
            r.Reward = reward;

            // Confidence: how much of this measurement is trustworthy.
            //  - sampleFactor: both phases need enough samples to be stable
            //  - controlFactor: a baseline needs several controls to exist
            //  - driftFactor: how many metrics actually had a baseline
            int minSamples = Math.Min(r.PreSamples, r.PostSamples);
            double sampleFactor = Math.Min(1.0, minSamples / 20.0);
            double controlFactor = Math.Min(1.0, r.ControlCount / 5.0);
            double driftFactor = weightSum > 0 ? (double)driftMetrics / CountAvailable(r.Has) : 0.0;
            r.Confidence = 0.4 * sampleFactor + 0.35 * controlFactor + 0.25 * driftFactor;
            if (r.Confidence < 0) r.Confidence = 0;
            if (r.Confidence > 1) r.Confidence = 1;

            if (r.Confidence < 0.3)
                r.Note = "low-confidence: few samples or no control baseline";
            return r;
        }

        private static int CountAvailable(bool[] has)
        {
            int n = 0;
            for (int i = 0; i < has.Length; i++) if (has[i]) n++;
            return n;
        }

        // =================================================================
        // Sampling
        // =================================================================

        [StructLayout(LayoutKind.Sequential)]
        private struct MemStatus
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        // The managed name is NativeMemStatus, but kernel32 exports the
        // function as GlobalMemoryStatusEx. Without EntryPoint the loader
        // looks for an export literally named "NativeMemStatus", fails with
        // EntryPointNotFoundException, and Capture()'s outer catch swallowed
        // it - so every metric came back null while the sampler still counted
        // samples. Records looked well-formed and were entirely empty.
        [DllImport("kernel32.dll", EntryPoint = "GlobalMemoryStatusEx", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool NativeMemStatus(ref MemStatus lpBuffer);

        private static PerformanceCounter _pcFaults;
        private static PerformanceCounter _pcCpu;
        private static PerformanceCounter _pcDpc;
        private static PerformanceCounter _pcIsr;
        private static PerformanceCounter _pcDiskQueue;
        private static PerformanceCounter _pcCtx;
        private static bool _countersTried;
        private static readonly object _counterLock = new object();

        // The probe reads frame time and temperature from the agent rather
        // than measuring them itself: the agent already owns the DXGI frame
        // tracker and the thermal sensors, and a second reader would fight
        // it for the same counters.
        private static Func<SystemState> _stateProvider;

        public static void Attach(Func<SystemState> provider)
        {
            _stateProvider = provider;
        }

        private static void EnsureCounters()
        {
            if (_countersTried) return;
            lock (_counterLock)
            {
                if (_countersTried) return;
                _countersTried = true;
                try { _pcFaults = new PerformanceCounter("Memory", "Page Faults/sec"); } catch { _pcFaults = null; }
                try { _pcCpu = new PerformanceCounter("Processor", "% Processor Time", "_Total"); } catch { _pcCpu = null; }
                try { _pcDpc = new PerformanceCounter("Processor", "% DPC Time", "_Total"); } catch { _pcDpc = null; }
                try { _pcIsr = new PerformanceCounter("Processor", "% Interrupt Time", "_Total"); } catch { _pcIsr = null; }
                try { _pcDiskQueue = new PerformanceCounter("PhysicalDisk", "Current Disk Queue Length", "_Total"); } catch { _pcDiskQueue = null; }
                try { _pcCtx = new PerformanceCounter("System", "Context Switches/sec"); } catch { _pcCtx = null; }

                // Rate counters return 0 on their first call. Prime them so
                // the first real sample is not a false zero.
                try { Prime(_pcFaults); } catch { }
                try { Prime(_pcCpu); } catch { }
                try { Prime(_pcDpc); } catch { }
                try { Prime(_pcIsr); } catch { }
                try { Prime(_pcCtx); } catch { }
            }
        }

        private static void Prime(PerformanceCounter pc)
        {
            if (pc == null) return;
            pc.NextValue();
            Thread.Sleep(60);
            pc.NextValue();
        }

        private static double Read(PerformanceCounter pc, bool[] has, int idx)
        {
            if (pc == null) return 0.0;
            try
            {
                float v = pc.NextValue();
                if (float.IsNaN(v) || float.IsInfinity(v)) return 0.0;
                has[idx] = true;
                return v;
            }
            catch { return 0.0; }
        }

        /// <summary>
        /// One real measurement of every metric. Never throws.
        /// </summary>
        public static MetricSnapshot Capture()
        {
            var s = MetricSnapshot.Empty();
            try
            {
                EnsureCounters();

                MemStatus mem = new MemStatus();
                mem.dwLength = (uint)Marshal.SizeOf(typeof(MemStatus));
                if (NativeMemStatus(ref mem))
                {
                    s.V[M_AVAIL_RAM_MB] = mem.ullAvailPhys / 1048576.0;
                    s.Has[M_AVAIL_RAM_MB] = true;
                    if (mem.ullTotalPageFile > 0)
                    {
                        double used = mem.ullTotalPageFile - mem.ullAvailPageFile;
                        s.V[M_COMMIT_PCT] = 100.0 * used / mem.ullTotalPageFile;
                        s.Has[M_COMMIT_PCT] = true;
                    }
                }

                // Read() returns the measured value and sets Has[idx]; the
                // return must be stored or the slot keeps its Empty() default
                // of 0.0. Discarding it made every counter metric read exactly
                // zero while Has[] reported it as measured - so records looked
                // valid, carried no NaN, and described nothing.
                s.V[M_PAGE_FAULTS] = Read(_pcFaults, s.Has, M_PAGE_FAULTS);
                s.V[M_CPU_PCT] = Read(_pcCpu, s.Has, M_CPU_PCT);
                s.V[M_DPC_PCT] = Read(_pcDpc, s.Has, M_DPC_PCT);
                s.V[M_ISR_PCT] = Read(_pcIsr, s.Has, M_ISR_PCT);
                s.V[M_DISK_QUEUE] = Read(_pcDiskQueue, s.Has, M_DISK_QUEUE);
                s.V[M_CTX_SWITCHES] = Read(_pcCtx, s.Has, M_CTX_SWITCHES);

                var provider = _stateProvider;
                if (provider != null)
                {
                    SystemState st = null;
                    try { st = provider(); } catch { st = null; }
                    if (st != null)
                    {
                        // Frame telemetry is only meaningful while a real
                        // render loop is being tracked. The agent reports
                        // reliability separately; an unreliable value must
                        // not enter the measurement.
                        if (st.FrameTimeMs > 0 && st.Fps > 0)
                        {
                            s.V[M_FRAME_MS] = st.FrameTimeMs;
                            s.Has[M_FRAME_MS] = true;
                        }
                        if (st.CpuTemp > 0)
                        {
                            s.V[M_CPU_TEMP_C] = st.CpuTemp;
                            s.Has[M_CPU_TEMP_C] = true;
                        }
                    }
                }
            }
            catch { /* a probe must never take the agent down */ }
            return s;
        }

        // =================================================================
        // Window machinery
        //
        // A window cannot ask for a "before" measurement after the action has
        // already run. Instead the sampler keeps a continuous rolling ring of
        // recent samples, and a window takes its pre phase from that ring. The
        // ring is only valid if the machine was quiet for the whole pre span,
        // so each window records _quietSinceUtc: a window may only start when
        // no other window is active AND the ring covers a full quiet pre span.
        // Anything else would attribute another action's effect to this one,
        // so the window is refused rather than measured badly.
        // =================================================================

        private sealed class Window
        {
            public string Id;
            public string Kind;
            public string Action;
            public string DecisionId;
            public int PostMs;
            public DateTime PhaseStart;
            public List<MetricSnapshot> Pre = new List<MetricSnapshot>();
            public List<MetricSnapshot> Post = new List<MetricSnapshot>();
        }

        private const int RING_CAPACITY = 96; // 48 s at 500 ms
        private const int MAX_ACTIVE_WINDOWS = 1;

        private static readonly object _lock = new object();
        private static readonly List<Window> _windows = new List<Window>();
        private static readonly List<OutcomeRecord> _recentControls = new List<OutcomeRecord>();
        private static readonly Queue<MetricSnapshot> _ring = new Queue<MetricSnapshot>(RING_CAPACITY);
        private static DateTime _quietSinceUtc = DateTime.UtcNow;
        private static Thread _sampler;
        private static volatile bool _stop;
        private static volatile bool _enabled = true;

        /// <summary>
        /// Turn the probe off entirely. The test runner sets this so the suite
        /// does not spawn perf counters or sampler threads.
        /// </summary>
        public static bool Enabled
        {
            get { return _enabled; }
            set { _enabled = value; }
        }

        /// <summary>True when a measurement window is currently running.</summary>
        public static bool IsMeasuring
        {
            get { lock (_lock) return _windows.Count > 0; }
        }

        private static string FilePath()
        {
            string dir = TestSandbox.DataRoot("outcomes",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClearWin", "outcomes"));
            try { if (!Directory.Exists(dir)) Directory.CreateDirectory(dir); } catch { }
            return Path.Combine(dir, "outcomes.jsonl");
        }

        private static void EnsureSampler()
        {
            if (_sampler != null) return;
            _stop = false;
            _sampler = new Thread(SamplerLoop);
            _sampler.IsBackground = true;
            _sampler.Name = "ClearWin.OutcomeProbe";
            _sampler.Start();
        }

        /// <summary>
        /// Starts measuring an action that has just been executed. The pre
        /// phase is taken from the rolling ring, so it reflects the machine
        /// immediately before the action. Returns the window id, or null when
        /// the probe is disabled, a window is already running, or the ring
        /// does not cover a full quiet pre span.
        /// </summary>
        public static string BeginAction(string decisionId, string action, int preMs = DEFAULT_PRE_MS, int postMs = DEFAULT_POST_MS)
        {
            return Begin("action", decisionId, action, preMs, postMs);
        }

        /// <summary>
        /// Starts a CONTROL window: identical timing to an action window, but
        /// nothing is executed. This is what makes a delta interpretable.
        /// </summary>
        public static string BeginControl(int preMs = DEFAULT_PRE_MS, int postMs = DEFAULT_POST_MS)
        {
            return Begin("control", "", "", preMs, postMs);
        }

        private static string Begin(string kind, string decisionId, string action, int preMs, int postMs)
        {
            if (!_enabled) return null;
            try
            {
                EnsureSampler();
                lock (_lock)
                {
                    if (_windows.Count >= MAX_ACTIVE_WINDOWS) return null;

                    DateTime now = DateTime.UtcNow;
                    if (preMs <= 0) preMs = DEFAULT_PRE_MS;
                    if (postMs <= 0) postMs = DEFAULT_POST_MS;

                    // Too short to yield a stable median at the sampling rate.
                    if (preMs < MIN_PRE_SAMPLES * SAMPLE_INTERVAL_MS) return null;

                    // The pre span must be entirely quiet. If the previous
                    // window ended inside it, this measurement would blend two
                    // actions and must be refused.
                    if ((now - _quietSinceUtc).TotalMilliseconds < preMs) return null;

                    DateTime cutoff = now.AddMilliseconds(-preMs);
                    var pre = new List<MetricSnapshot>();
                    foreach (var s in _ring)
                        if (s.Utc >= cutoff) pre.Add(s);

                    // Need enough samples for a stable median.
                    if (pre.Count < MIN_PRE_SAMPLES) return null;

                    var w = new Window
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Kind = kind,
                        Action = action ?? "",
                        DecisionId = decisionId ?? "",
                        PostMs = postMs,
                        PhaseStart = now,
                        Pre = pre
                    };
                    _windows.Add(w);
                    return w.Id;
                }
            }
            catch { return null; }
        }

        /// <summary>
        /// Kept for callers that mark an action after starting a window. With
        /// the rolling-ring design the action has already run when the window
        /// opens, so this is a no-op retained for API stability.
        /// </summary>
        public static void MarkActionApplied(string windowId)
        {
        }

        private static void SamplerLoop()
        {
            while (!_stop)
            {
                try
                {
                    Thread.Sleep(SAMPLE_INTERVAL_MS);
                    if (!_enabled) continue;

                    var snap = Capture();
                    var finished = new List<Window>();

                    lock (_lock)
                    {
                        if (_ring.Count >= RING_CAPACITY) _ring.Dequeue();
                        _ring.Enqueue(snap);

                        for (int i = _windows.Count - 1; i >= 0; i--)
                        {
                            var w = _windows[i];
                            double elapsed = (DateTime.UtcNow - w.PhaseStart).TotalMilliseconds;
                            if (w.Post.Count < MAX_SAMPLES_PER_PHASE) w.Post.Add(snap);
                            if (elapsed >= w.PostMs)
                            {
                                _windows.RemoveAt(i);
                                finished.Add(w);
                            }
                        }
                    }

                    for (int i = 0; i < finished.Count; i++) Finalize(finished[i]);
                }
                catch { /* keep the sampler alive */ }
            }
        }

        private static void Finalize(Window w)
        {
            try
            {
                DriftBaseline baseline;
                lock (_lock)
                {
                    baseline = BuildBaseline(_recentControls);
                }

                var rec = BuildRecord(w.Kind, w.Action, w.DecisionId, w.Pre, w.Post, baseline);

                lock (_lock)
                {
                    if (rec.Kind == "control")
                    {
                        _recentControls.Add(rec);
                        while (_recentControls.Count > BASELINE_CONTROL_COUNT)
                            _recentControls.RemoveAt(0);
                    }
                    // The machine is only quiet again once this window closed.
                    _quietSinceUtc = DateTime.UtcNow;
                }

                Append(rec);
            }
            catch (Exception ex)
            {
                CWLog.Error("OutcomeProbe.Finalize", ex);
            }
        }

        private static void Append(OutcomeRecord rec)
        {
            try
            {
                string path = FilePath();
                lock (_lock)
                {
                    try
                    {
                        var fi = new FileInfo(path);
                        if (fi.Exists && fi.Length > MAX_FILE_BYTES)
                        {
                            string bak = path + ".bak";
                            if (File.Exists(bak)) File.Delete(bak);
                            File.Move(path, bak);
                        }
                    }
                    catch { /* rotation is best-effort */ }

                    File.AppendAllText(path, rec.ToJson() + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch (Exception ex)
            {
                CWLog.Error("OutcomeProbe.Append", ex);
            }
        }

        /// <summary>
        /// Stops the sampler and clears state. Used by tests and on shutdown.
        /// </summary>
        public static void Shutdown()
        {
            _stop = true;
            lock (_lock)
            {
                _windows.Clear();
                _ring.Clear();
                _quietSinceUtc = DateTime.UtcNow;
            }
            var t = _sampler;
            _sampler = null;
            if (t != null && t.IsAlive)
            {
                try { t.Join(1500); } catch { }
            }
        }

        // =================================================================
        // Measured impact, for the UI.
        //
        // The decision cards used to show a hand-written sentence per action
        // ("raises foreground priority, sets the kernel timer to 1.0 ms, ...").
        // That is a claim about what the action is supposed to do, presented in
        // the same visual slot a measurement would occupy. These aggregates
        // come from outcomes.jsonl instead, so the UI can show what was
        // actually measured — or say plainly that nothing has been measured yet.
        //
        // Only ACTION windows with confidence >= 0.5 are aggregated. A record
        // below that is too weak to quote.
        // =================================================================

        public sealed class ImpactAggregate
        {
            public string Action;
            public int Samples;
            public double MeanReward;
            public double MeanConfidence;
            public int Positive;      // reward > 0.05
            public int Negative;      // reward < -0.05
            public int Neutral;
            // Median adjusted delta per metric, in the metric's own units.
            public double[] MedianAdjusted = new double[METRIC_COUNT];
            public bool[] HasMedian = new bool[METRIC_COUNT];
        }

        private const double MIN_CONFIDENCE_FOR_UI = 0.5;

        public static ImpactAggregate Aggregate(string action, List<OutcomeRecord> records)
        {
            if (records == null || string.IsNullOrEmpty(action)) return null;

            var picked = new List<OutcomeRecord>();
            for (int i = 0; i < records.Count; i++)
            {
                var r = records[i];
                if (r == null || r.Kind != "action") continue;
                if (!string.Equals(r.Action, action, StringComparison.OrdinalIgnoreCase)) continue;
                if (r.Confidence < MIN_CONFIDENCE_FOR_UI) continue;
                picked.Add(r);
            }
            if (picked.Count == 0) return null;

            var agg = new ImpactAggregate { Action = action, Samples = picked.Count };
            double rewardSum = 0, confSum = 0;
            for (int i = 0; i < picked.Count; i++)
            {
                rewardSum += picked[i].Reward;
                confSum += picked[i].Confidence;
                if (picked[i].Reward > 0.05) agg.Positive++;
                else if (picked[i].Reward < -0.05) agg.Negative++;
                else agg.Neutral++;
            }
            agg.MeanReward = rewardSum / picked.Count;
            agg.MeanConfidence = confSum / picked.Count;

            var buf = new List<double>(picked.Count);
            for (int m = 0; m < METRIC_COUNT; m++)
            {
                buf.Clear();
                for (int i = 0; i < picked.Count; i++)
                {
                    var r = picked[i];
                    if (!r.Has[m]) continue;
                    // Adjusted is in scale units; convert back to real units so
                    // the UI can say "MB" rather than "scale units".
                    buf.Add(r.Adjusted[m] * MetricScale[m] * MetricDirection[m]);
                }
                if (buf.Count < 3) continue;
                agg.MedianAdjusted[m] = Median(buf);
                agg.HasMedian[m] = true;
            }
            return agg;
        }

        /// <summary>
        /// Reads outcomes.jsonl and returns one JSON object per action that has
        /// usable measurements. Actions with no measurement are omitted, so the
        /// UI can tell "not measured" from "measured as zero".
        /// </summary>
        public static string GetMeasuredImpactJson()
        {
            try
            {
                var records = ReadRecordsFromDisk();
                var byAction = new Dictionary<string, List<OutcomeRecord>>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < records.Count; i++)
                {
                    var r = records[i];
                    if (r == null || r.Kind != "action" || string.IsNullOrEmpty(r.Action)) continue;
                    List<OutcomeRecord> list;
                    if (!byAction.TryGetValue(r.Action, out list))
                    {
                        list = new List<OutcomeRecord>();
                        byAction[r.Action] = list;
                    }
                    list.Add(r);
                }

                var sb = new StringBuilder(1024);
                sb.Append("{");
                bool first = true;
                foreach (var kv in byAction)
                {
                    var agg = Aggregate(kv.Key, kv.Value);
                    if (agg == null) continue;
                    if (!first) sb.Append(",");
                    first = false;

                    sb.Append("\"").Append(kv.Key.Replace("\"", "")).Append("\":{");
                    sb.Append("\"samples\":").Append(agg.Samples).Append(",");
                    sb.Append("\"meanReward\":").Append(agg.MeanReward.ToString("F4", CultureInfo.InvariantCulture)).Append(",");
                    sb.Append("\"meanConfidence\":").Append(agg.MeanConfidence.ToString("F3", CultureInfo.InvariantCulture)).Append(",");
                    sb.Append("\"positive\":").Append(agg.Positive).Append(",");
                    sb.Append("\"negative\":").Append(agg.Negative).Append(",");
                    sb.Append("\"neutral\":").Append(agg.Neutral).Append(",");
                    sb.Append("\"metric_order\":\"").Append(string.Join(",", MetricNames)).Append("\",");
                    sb.Append("\"medianAdjusted\":[");
                    for (int m = 0; m < METRIC_COUNT; m++)
                    {
                        if (m > 0) sb.Append(",");
                        sb.Append(agg.HasMedian[m]
                            ? agg.MedianAdjusted[m].ToString("F3", CultureInfo.InvariantCulture)
                            : "null");
                    }
                    sb.Append("]}");
                }
                sb.Append("}");
                return sb.ToString();
            }
            catch (Exception ex)
            {
                CWLog.Error("OutcomeProbe.GetMeasuredImpactJson", ex);
                return "{}";
            }
        }

        /// <summary>
        /// Parses outcomes.jsonl back into records. Tolerant by design: a
        /// truncated or malformed line is skipped rather than failing the read.
        /// </summary>
        public static List<OutcomeRecord> ReadRecordsFromDisk()
        {
            var list = new List<OutcomeRecord>();
            try
            {
                string path = FilePath();
                if (!File.Exists(path)) return list;
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                for (int i = 0; i < lines.Length; i++)
                {
                    var r = ParseRecord(lines[i]);
                    if (r != null) list.Add(r);
                }
            }
            catch (Exception ex)
            {
                CWLog.Error("OutcomeProbe.ReadRecords", ex);
            }
            return list;
        }

        private static OutcomeRecord ParseRecord(string line)
        {
            if (string.IsNullOrEmpty(line)) return null;
            try
            {
                var r = new OutcomeRecord();
                r.Id = ReadJsonString(line, "id");
                r.Kind = ReadJsonString(line, "kind");
                r.Action = ReadJsonString(line, "action");
                r.DecisionId = ReadJsonString(line, "decision_id");
                r.Reward = ReadJsonNumber(line, "reward");
                r.Confidence = ReadJsonNumber(line, "confidence");
                r.ControlCount = (int)ReadJsonNumber(line, "control_count");
                // Sample counts must survive the round trip. Confidence is
                // derived from them, so dropping them made every re-read
                // record look like it had no samples at all.
                r.PreSamples = (int)ReadJsonNumber(line, "pre_samples");
                r.PostSamples = (int)ReadJsonNumber(line, "post_samples");

                double[] pre = ReadJsonArray(line, "pre");
                double[] post = ReadJsonArray(line, "post");
                double[] adj = ReadJsonArray(line, "adjusted");
                for (int m = 0; m < METRIC_COUNT; m++)
                {
                    if (pre != null && m < pre.Length && !double.IsNaN(pre[m])) { r.Pre[m] = pre[m]; r.Has[m] = true; }
                    if (post != null && m < post.Length && !double.IsNaN(post[m])) r.Post[m] = post[m];
                    if (adj != null && m < adj.Length && !double.IsNaN(adj[m])) r.Adjusted[m] = adj[m];
                }
                if (string.IsNullOrEmpty(r.Kind)) return null;
                return r;
            }
            catch { return null; }
        }

        private static string ReadJsonString(string json, string key)
        {
            int k = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (k < 0) return "";
            int colon = json.IndexOf(':', k);
            if (colon < 0) return "";
            int i = colon + 1;
            while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
            if (i >= json.Length || json[i] != '"') return "";
            int end = json.IndexOf('"', i + 1);
            if (end < 0) return "";
            return json.Substring(i + 1, end - i - 1);
        }

        private static double ReadJsonNumber(string json, string key)
        {
            int k = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (k < 0) return 0;
            int colon = json.IndexOf(':', k);
            if (colon < 0) return 0;
            int i = colon + 1;
            while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
            int end = i;
            while (end < json.Length && (char.IsDigit(json[end]) || json[end] == '.' || json[end] == '-' || json[end] == '+')) end++;
            double d;
            if (end <= i) return 0;
            return double.TryParse(json.Substring(i, end - i), NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : 0;
        }

        /// <summary>Returns null where the JSON value was null, NaN where absent.</summary>
        private static double[] ReadJsonArray(string json, string key)
        {
            int k = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (k < 0) return null;
            int open = json.IndexOf('[', k);
            if (open < 0) return null;
            int close = json.IndexOf(']', open);
            if (close < 0) return null;
            string body = json.Substring(open + 1, close - open - 1);
            string[] parts = body.Split(',');
            var arr = new double[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                string t = parts[i].Trim();
                double d;
                arr[i] = (t == "null" || !double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                    ? double.NaN : d;
            }
            return arr;
        }
    }
}
