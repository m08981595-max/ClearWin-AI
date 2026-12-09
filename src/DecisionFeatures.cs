using System;
using System.Globalization;
using System.Text;

namespace ClearWin
{
    // =====================================================================
    // DecisionFeatures — the state vector recorded with every decision.
    //
    // WHY THIS FILE EXISTS
    // The weight trainer used a 9-feature vector on a 0..1 scale
    // (ram_pct, commit_pct, cpu_pct, idle_min, bloat_ratio, crit_flag,
    // disk_feature, trim_cooldown, aspm_hazard). Several of those features
    // are not measured anywhere in the C# engine: there is no ASPM hazard
    // signal, no idle-minutes signal, no trim-cooldown signal, and no disk
    // throughput in MB/s. A policy trained on them can therefore never be
    // evaluated at runtime, which is exactly the gap that let a wrong file
    // pass the shape audit in December.
    //
    // Training on real outcomes means the features must be real. This vector
    // is built only from values the engine actually measures, and each entry
    // names its source. The offline trainer must consume THIS order.
    //
    // Scale: raw units, as measured. A policy file that uses another scale
    // must declare it and will be rejected by the mapping check.
    // =====================================================================
    public sealed class DecisionFeatures
    {
        public const int F_CPU_PCT = 0;
        public const int F_RAM_PCT = 1;
        public const int F_GPU_PCT = 2;
        public const int F_DISK_PCT = 3;
        public const int F_CPU_TEMP_C = 4;
        public const int F_AVAIL_RAM_MB = 5;
        public const int F_COMMIT_PCT = 6;
        public const int F_PAGE_FAULTS = 7;
        public const int F_DPC_PCT = 8;
        public const int F_ISR_PCT = 9;
        public const int F_DISK_QUEUE = 10;
        public const int F_CTX_SWITCHES = 11;
        public const int F_FRAME_MS = 12;
        public const int F_FPS = 13;
        public const int F_IS_GAME = 14;
        public const int F_PROCESS_COUNT = 15;
        public const int COUNT = 16;

        public static readonly string[] Order = new string[]
        {
            "cpu_pct",               // SystemState.CpuUsage
            "ram_pct",               // SystemState.RamUsage
            "gpu_pct",               // SystemState.GpuUsage
            "disk_pct",              // SystemState.DiskUsage
            "cpu_temp_c",            // SystemState.CpuTemp
            "avail_ram_mb",          // OutcomeProbe / GlobalMemoryStatusEx
            "commit_pct",            // OutcomeProbe / GlobalMemoryStatusEx
            "page_faults_per_sec",   // perf counter "Memory"
            "dpc_pct",               // perf counter "Processor"
            "isr_pct",               // perf counter "Processor"
            "disk_queue_length",     // perf counter "PhysicalDisk"
            "ctx_switches_per_sec",  // perf counter "System"
            "frame_time_ms",         // agent frame tracker (only when reliable)
            "fps",                   // agent frame tracker (only when reliable)
            "is_game",               // SystemState.IsGame, 0/1
            "process_count"          // SystemState.ProcessCount
        };

        public const string Scale = "raw";

        public double[] V = new double[COUNT];
        public bool[] Has = new bool[COUNT];
        public DateTime Utc = DateTime.UtcNow;

        /// <summary>
        /// Builds the vector from the agent state plus one live probe sample.
        /// Passing probe == null leaves the probe-backed slots unmeasured
        /// rather than inventing a zero.
        /// </summary>
        public static DecisionFeatures Build(SystemState st, OutcomeProbe.MetricSnapshot probe, bool frameReliable)
        {
            var f = new DecisionFeatures();
            if (st != null)
            {
                Set(f, F_CPU_PCT, st.CpuUsage);
                Set(f, F_RAM_PCT, st.RamUsage);
                Set(f, F_GPU_PCT, st.GpuUsage);
                Set(f, F_DISK_PCT, st.DiskUsage);
                if (st.CpuTemp > 0) Set(f, F_CPU_TEMP_C, st.CpuTemp);
                Set(f, F_IS_GAME, st.IsGame ? 1.0 : 0.0);
                Set(f, F_PROCESS_COUNT, st.ProcessCount);

                // Stale frame telemetry is the agent's own known failure mode:
                // a hidden window reports the last render rate, which is not a
                // real FPS. Never record it as a feature.
                if (frameReliable && st.Fps > 0 && st.FrameTimeMs > 0)
                {
                    Set(f, F_FRAME_MS, st.FrameTimeMs);
                    Set(f, F_FPS, st.Fps);
                }
            }

            if (probe.V != null && probe.Has != null)
            {
                Copy(probe, OutcomeProbe.M_AVAIL_RAM_MB, f, F_AVAIL_RAM_MB);
                Copy(probe, OutcomeProbe.M_COMMIT_PCT, f, F_COMMIT_PCT);
                Copy(probe, OutcomeProbe.M_PAGE_FAULTS, f, F_PAGE_FAULTS);
                Copy(probe, OutcomeProbe.M_DPC_PCT, f, F_DPC_PCT);
                Copy(probe, OutcomeProbe.M_ISR_PCT, f, F_ISR_PCT);
                Copy(probe, OutcomeProbe.M_DISK_QUEUE, f, F_DISK_QUEUE);
                Copy(probe, OutcomeProbe.M_CTX_SWITCHES, f, F_CTX_SWITCHES);
            }
            return f;
        }

        private static void Set(DecisionFeatures f, int idx, double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return;
            f.V[idx] = v;
            f.Has[idx] = true;
        }

        private static void Copy(OutcomeProbe.MetricSnapshot probe, int from, DecisionFeatures f, int to)
        {
            if (!probe.Has[from]) return;
            Set(f, to, probe.V[from]);
        }

        public int MeasuredCount()
        {
            int n = 0;
            for (int i = 0; i < Has.Length; i++) if (Has[i]) n++;
            return n;
        }

        public string ToJsonArray()
        {
            var sb = new StringBuilder(256);
            sb.Append("[");
            for (int i = 0; i < COUNT; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append(Has[i] ? V[i].ToString("F4", CultureInfo.InvariantCulture) : "null");
            }
            sb.Append("]");
            return sb.ToString();
        }
    }
}
