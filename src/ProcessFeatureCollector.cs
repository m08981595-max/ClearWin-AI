// PROCFEATURES-V1 ============================================================
// ProcessFeatureCollector.cs — UPGRADE ITEM #2: process-level feature enrichment.
//
// Self-contained collector that answers "WHO is pressuring the system":
// top RAM consumers, RAM concentration, per-process growth, thread/handle
// totals. It merges its process-level extras with the 18 base telemetry
// features (exact order/semantics mirrored from MLFeatureVector in
// src\SmartAgent.MLModel.cs BuildFV(SystemState)) into ONE enriched vector:
//
//   [0..17]  base features (see FIXES_FEATURES_LOG.md for the mapping table)
//   [18]     top1RAMShare      — top non-system process WS / used RAM, 0-100 %
//   [19]     top3RAMShare      — top-3 non-system combined share, 0-100 %
//   [20]     ramConcentration  — Herfindahl (sum of squared top-10 shares) x100, 0-100
//   [21]     topProcessGrowth  — top process WS change over ~60 s, 0-100, 50 = no change
//   [22]     totalThreadCount  — min(100, totalThreads / 10)
//   [23]     totalHandleCount  — min(100, totalHandles / 20)
//   [24]     processCountDelta — new processes in last ~60 s, clamped 0-100
//   [25]     topProcessIsGame  — 0/1 (local mirror of KNOWN_GAMES + GAME_INDICATORS)
//   [26]     topProcessIsSystem— 0/1 (raw top incl. system; mirror of SYSTEM_PROCESSES)
//   [27]     pageFaultsDelta   — RESERVED, always 0 (P/Invoke deliberately skipped,
//                                see FIXES_FEATURES_LOG.md "P/Invoke decision")
//
// DESIGN NOTES (isolation > dedup):
//   * This collector owns its OWN lightweight process cache (refresh <= once
//     per 3 s, same interval pattern as SmartAgent._cachedProcesses) and does
//     NOT reference any SmartAgent/MainWindow state. The tradeoff is a second
//     Process.GetProcesses() enumeration every ~3 s on top of the engine's own
//     cache; that cost is accepted deliberately so this subsystem can never
//     deadlock, corrupt, or be corrupted by the god-object caches.
//   * Unlike SmartAgent (which caches live Process[] objects and fights
//     disposal races), this cache extracts immutable scalars (pid, name,
//     working set, handles, threads, cpu-ms) and disposes every Process
//     handle immediately — no Process objects escape the refresh.
//   * Collect() never throws, always returns EnrichedFeatureCount finite
//     doubles, and is safe to call from the tick thread.
// PROCFEATURES-V1 ============================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace ClearWin
{
    // PROCFEATURES-V1
    public static class ProcessFeatureCollector
    {
        // ---- Contract members (the parallel predictor agent codes against these) ----

        /// <summary>Must match the MLFeatureVector feature order in src\SmartAgent.MLModel.cs.</summary>
        public const int BaseFeatureCount = 18;

        /// <summary>Process-level extras produced by this collector (9 active + 1 reserved zero slot).</summary>
        private const int ExtraFeatureCount = 10;

        /// <summary>Total enriched vector length = BaseFeatureCount + ExtraFeatureCount = 28.</summary>
        public static int EnrichedFeatureCount { get { return BaseFeatureCount + ExtraFeatureCount; } }

        // Extra-feature indices (documented in FIXES_FEATURES_LOG.md)
        private const int IDX_TOP1_RAM_SHARE = 18;
        private const int IDX_TOP3_RAM_SHARE = 19;
        private const int IDX_RAM_CONCENTRATION = 20;
        private const int IDX_TOP_PROCESS_GROWTH = 21;
        private const int IDX_TOTAL_THREADS = 22;
        private const int IDX_TOTAL_HANDLES = 23;
        private const int IDX_PROCESS_COUNT_DELTA = 24;
        private const int IDX_TOP_IS_GAME = 25;
        private const int IDX_TOP_IS_SYSTEM = 26;
        private const int IDX_PAGE_FAULTS_DELTA = 27; // reserved, always 0 (no P/Invoke)

        // ---- Cache tuning (mirrors SmartAgent's 3 s process-cache pattern) ----
        private const double PROCESS_CACHE_INTERVAL_SECONDS = 3.0;
        private const double RETRY_AFTER_FAILURE_SECONDS = 1.0;   // bound hot retries when GetProcesses throws
        private const double GROWTH_WINDOW_SECONDS = 50.0;         // per-PID working-set reference age (~60 s bucket)
        private const double GROWTH_STALE_SECONDS = 150.0;         // growth value older than this decays to neutral 50
        private const double NEW_PROCESS_WINDOW_SECONDS = 60.0;    // "new processes in last ~60 s"
        private const long BYTES_PER_GB = 1073741824L;
        private const long TICKS_PER_SECOND = 10000000L;
        // Process.Threads.Count is the only expensive read (it materializes a thread
        // collection per process). Budget-cap it so a tick-thread refresh can never
        // stall for seconds. totalThreadCount saturates at 1000 threads anyway
        // (min(100, t/10)), so partial thread counts are harmless in practice.
        private const int THREAD_ENUM_BUDGET_MS = 300;

        // ---- Internal cache state (all mutated ONLY under _refreshLock) ----
        private static readonly object _refreshLock = new object();
        private static volatile ProcessSnapshot _snapshot;                 // immutable, published by reference swap
        private static Dictionary<int, long> _firstSeen = new Dictionary<int, long>();   // pid -> first-seen UTC ticks
        private static Dictionary<int, ProcRow> _rows = new Dictionary<int, ProcRow>();  // pid -> growth/reference row
        private static DateTime _lastRefreshAttempt = DateTime.MinValue;
        private static int _enumerationCount;                              // test hook: real GetProcesses() calls
        // PROCFEATURES-V1: on the FIRST refreshes every live PID looks "new"
        // (no history older than the 60 s window yet), which would peg
        // processCountDelta at its clamp. Report the neutral 0 until 60 s of
        // collector history exist, so the delta only ever reflects genuine
        // process churn.
        private static bool _historyWarmed;
        private static long _historyStartTicks;

        // =====================================================================
        //  Public entry point
        // =====================================================================

        /// <summary>
        /// Builds the enriched telemetry vector: 18 base features mapped from
        /// <paramref name="state"/> + 10 process-level extras from the internal
        /// cache. Never throws; every element is always a finite double.
        /// </summary>
        // PROCFEATURES-V1
        public static double[] Collect(SystemState state)
        {
            double[] v = new double[EnrichedFeatureCount];
            SystemState s = state;
            try
            {
                if (s == null) s = new SystemState(); // PROCFEATURES-V1: null-tolerant

                // ---- Base 18: exact order/semantics of MLFeatureVector.ToArray()
                //      and of BuildFV(SystemState s) in src\SmartAgent.MLModel.cs ----
                v[0] = s.CpuUsage;
                v[1] = s.RamUsage;
                v[2] = s.GpuUsage;
                v[3] = s.DiskUsage;
                v[4] = s.CpuTemp;
                v[5] = s.GpuTemp;
                v[6] = s.Fps;
                v[7] = s.Fps01Low;
                v[8] = s.FpsStability;
                v[9] = s.ProcessCount;
                DateTime now = DateTime.Now;
                v[10] = now.Hour + now.Minute / 60.0;   // HourOfDay (same formula as BuildFV)
                v[11] = now.Minute;                      // MinuteOfHour
                v[12] = s.IsGame ? 1.0 : 0.0;            // IsGaming
                // IsOnBattery: BuildFV(s) ORs the agent-private _isOnBattery flag;
                // this collector is self-contained, so it uses !IsCharging only.
                v[13] = s.IsCharging ? 0.0 : 1.0;
                v[14] = s.BatteryLevel;                  // no _batteryPercent fallback available (self-contained)
                // Trends: SystemState carries no previous-state pair; BuildFV(s)
                // (explicit-snapshot path) sets all three trends to 0 = "no change".
                // Mirrored here verbatim (see log for the neutral-value rationale).
                v[15] = 0.0; // CpuTrend
                v[16] = 0.0; // RamTrend
                v[17] = 0.0; // TempTrend

                // ---- Extra 10: process-level features ----
                ProcessSnapshot snap = null;
                try { snap = GetSnapshot(); } catch { snap = null; } // PROCFEATURES-V1: enumeration failure -> neutral extras
                FillExtras(v, s, snap);

                Sanitize(v);
                return v;
            }
            catch
            {
                // PROCFEATURES-V1: absolute fallback — neutral base + neutral extras, still finite.
                try
                {
                    for (int i = 0; i < v.Length; i++) v[i] = 0.0;
                    if (s != null)
                    {
                        // Best-effort base salvage (plain field reads cannot throw).
                        v[0] = s.CpuUsage; v[1] = s.RamUsage; v[2] = s.GpuUsage; v[3] = s.DiskUsage;
                        v[4] = s.CpuTemp; v[5] = s.GpuTemp; v[6] = s.Fps; v[7] = s.Fps01Low; v[8] = s.FpsStability;
                        v[9] = s.ProcessCount; v[12] = s.IsGame ? 1.0 : 0.0; v[13] = s.IsCharging ? 0.0 : 1.0;
                        v[14] = s.BatteryLevel;
                    }
                    v[IDX_TOP_PROCESS_GROWTH] = 50.0;
                }
                catch { /* keep zeros */ }
                Sanitize(v);
                return v;
            }
        }

        // =====================================================================
        //  Cache refresh (3 s interval, serialized, immutable-snapshot publish)
        // =====================================================================

        private static ProcessSnapshot GetSnapshot()
        {
            ProcessSnapshot snap = _snapshot;
            DateTime now = DateTime.UtcNow;
            if (snap != null && (now - snap.Time).TotalSeconds < PROCESS_CACHE_INTERVAL_SECONDS) return snap;

            lock (_refreshLock)
            {
                snap = _snapshot;
                now = DateTime.UtcNow;
                if (snap != null && (now - snap.Time).TotalSeconds < PROCESS_CACHE_INTERVAL_SECONDS) return snap;
                if ((now - _lastRefreshAttempt).TotalSeconds < RETRY_AFTER_FAILURE_SECONDS && snap != null) return snap;
                _lastRefreshAttempt = now;

                ProcessSnapshot fresh = RefreshSnapshot();
                if (fresh != null)
                {
                    _snapshot = fresh; // PROCFEATURES-V1: atomic reference swap; old snapshot is immutable
                    return fresh;
                }
                if (snap != null) return snap; // enumeration failed: keep last good snapshot
                return EmptySnapshot(now);     // first call failed: neutral snapshot
            }
        }

        // PROCFEATURES-V1: caller MUST hold _refreshLock. Returns null only when
        // Process.GetProcesses() itself throws (caller then keeps the old snapshot).
        private static ProcessSnapshot RefreshSnapshot()
        {
            Interlocked.Increment(ref _enumerationCount);
            Process[] procs;
            try { procs = Process.GetProcesses(); }
            catch { return null; }

            bool firstEverRefresh = !_historyWarmed; // PROCFEATURES-V1 warmup guard
            DateTime now = DateTime.UtcNow;
            long nowTicks = now.Ticks;

            List<ProcRec> list = new List<ProcRec>(procs.Length > 0 ? procs.Length : 16);
            long totalThreads = 0, totalHandles = 0, totalWs = 0;
            Stopwatch budget = Stopwatch.StartNew();

            for (int i = 0; i < procs.Length; i++)
            {
                Process p = procs[i];
                if (p == null) continue;
                try
                {
                    // PROCFEATURES-V1: HasExited can throw Win32Exception (access
                    // denied) for other-user/protected SYSTEM processes — verified
                    // empirically (98/175 on the dev machine). Guard it per-read so
                    // those processes still contribute to totals; only skip when it
                    // positively reports exit.
                    bool exited = false;
                    try { exited = p.HasExited; } catch { }
                    if (exited) continue;
                    // PROCFEATURES-V1: every read guarded individually — a single
                    // denied property must never drop the process from the totals.
                    int pid = 0;
                    try { pid = p.Id; } catch { }
                    string name = null;
                    try { name = p.ProcessName; } catch { }
                    if (pid <= 0 && string.IsNullOrEmpty(name)) continue; // truly unreadable: cannot count it either
                    long ws = 0; int threads = 0; int handles = 0; double cpuMs = 0.0;
                    try { ws = p.WorkingSet64; } catch { }
                    try { handles = p.HandleCount; } catch { }
                    try { cpuMs = p.TotalProcessorTime.TotalMilliseconds; } catch { }
                    if (budget.ElapsedMilliseconds < THREAD_ENUM_BUDGET_MS)
                    {
                        try { threads = p.Threads.Count; } catch { } // only expensive read — budget-capped
                    }
                    totalWs += ws; totalHandles += handles; totalThreads += threads;
                    list.Add(new ProcRec { Pid = pid, Name = name, Ws = ws, Threads = threads, Handles = handles, CpuMs = cpuMs });
                }
                catch { /* per-process access denied / exited mid-read: skip, keep totals honest */ }
                finally { try { p.Dispose(); } catch { } } // PROCFEATURES-V1: no Process object escapes this method
            }

            // ---- Attribution: system processes are EXCLUDED from top-consumer
            //      attribution (not attributable pressure) but COUNTED in totals. ----
            List<ProcRec> nonSys = new List<ProcRec>(list.Count);
            ProcRec rawTop = new ProcRec(); bool haveRaw = false;
            for (int i = 0; i < list.Count; i++)
            {
                ProcRec r = list[i];
                // PROCFEATURES-V1: a process whose name is unreadable cannot be
                // classified, so it is excluded from attribution (conservative:
                // unknown != attributable) but still counted in totals/raw top.
                if (!string.IsNullOrEmpty(r.Name) && !IsSystemProcess(r.Name)) nonSys.Add(r);
                if (!haveRaw || r.Ws > rawTop.Ws) { rawTop = r; haveRaw = true; }
            }
            nonSys.Sort((a, b) => b.Ws.CompareTo(a.Ws));

            double[] top10 = new double[10];
            for (int i = 0; i < nonSys.Count && i < 10; i++) top10[i] = (double)nonSys[i].Ws;

            // ---- Per-PID history: first-seen (for processCountDelta) and a
            //      >=50 s working-set reference bucket (for topProcessGrowth).
            //      Dictionaries are REBUILT each refresh so dead PIDs are pruned
            //      automatically and memory stays bounded by the live process count. ----
            Dictionary<int, long> firstSeenNew = new Dictionary<int, long>(_firstSeen.Count + list.Count);
            Dictionary<int, ProcRow> rowsNew = new Dictionary<int, ProcRow>(_rows.Count + list.Count);
            long cutoff60 = nowTicks - (long)(NEW_PROCESS_WINDOW_SECONDS * TICKS_PER_SECOND);

            for (int i = 0; i < list.Count; i++)
            {
                ProcRec r = list[i];
                if (r.Pid <= 0) continue; // PROCFEATURES-V1: unidentifiable pid — no history tracking

                long fs;
                if (!_firstSeen.TryGetValue(r.Pid, out fs)) fs = nowTicks; // new PID this refresh
                firstSeenNew[r.Pid] = fs;

                ProcRow row;
                if (!_rows.TryGetValue(r.Pid, out row))
                {
                    row = new ProcRow();
                    row.GrowthValue = 50.0;      // PROCFEATURES-V1: neutral = no change
                    row.GrowthTimeTicks = nowTicks; // until the first reference interval completes
                }
                bool haveRef = row.RefWorkingSetBytes > 0;
                double refAgeSec = haveRef ? (double)(nowTicks - row.RefTimeTicks) / (double)TICKS_PER_SECOND : 0.0;
                if (!haveRef || refAgeSec >= GROWTH_WINDOW_SECONDS)
                {
                    if (haveRef && refAgeSec >= GROWTH_WINDOW_SECONDS && row.RefWorkingSetBytes > 0)
                    {
                        double pct = ((double)r.Ws - (double)row.RefWorkingSetBytes) / (double)row.RefWorkingSetBytes * 100.0;
                        // 50 = no change; +100 % growth saturates at 100; halving lands at 25.
                        row.GrowthValue = Clamp(50.0 + pct * 0.5, 0.0, 100.0);
                        row.GrowthTimeTicks = nowTicks;
                    }
                    row.RefWorkingSetBytes = r.Ws;
                    row.RefTimeTicks = nowTicks;
                }
                // Contract asks the cache to track per-PID prev cpu/handles/threads as
                // well; retained for future per-process-CPU extras (V1 features consume
                // only the working-set history).
                row.PrevCpuMs = r.CpuMs;
                row.PrevHandles = r.Handles;
                row.PrevThreads = r.Threads;
                rowsNew[r.Pid] = row;
            }

            int newIn60 = 0;
            foreach (KeyValuePair<int, long> kv in firstSeenNew)
            {
                if (kv.Value >= cutoff60) newIn60++;
            }

            _firstSeen = firstSeenNew;
            _rows = rowsNew;

            // ---- Snapshot assembly (immutable from here on) ----
            ProcRec top = nonSys.Count > 0 ? nonSys[0] : new ProcRec();
            double topGrowth = 50.0;
            if (nonSys.Count > 0)
            {
                ProcRow row;
                long staleTicks = (long)(GROWTH_STALE_SECONDS * TICKS_PER_SECOND);
                if (rowsNew.TryGetValue(top.Pid, out row) && (nowTicks - row.GrowthTimeTicks) <= staleTicks)
                {
                    topGrowth = Clamp(row.GrowthValue, 0.0, 100.0);
                }
            }

            ProcessSnapshot snap = new ProcessSnapshot();
            snap.Time = now;
            snap.EnumerationOk = true;
            snap.TotalCount = list.Count;
            snap.TotalThreads = totalThreads;
            snap.TotalHandles = totalHandles;
            snap.TotalWorkingSetBytes = totalWs;
            snap.AttributedCount = nonSys.Count;
            snap.Top10WorkingSetBytes = top10;
            snap.TopAttributedName = nonSys.Count > 0 ? (nonSys[0].Name ?? string.Empty) : string.Empty;
            snap.TopAttributedPid = nonSys.Count > 0 ? nonSys[0].Pid : 0;
            snap.TopAttributedGrowth = topGrowth;
            snap.TopAttributedIsGame = nonSys.Count > 0 && IsGameProcessName(nonSys[0].Name);
            snap.RawTopName = haveRaw ? (rawTop.Name ?? string.Empty) : string.Empty;
            snap.RawTopIsSystem = haveRaw && IsSystemProcess(rawTop.Name);
            // PROCFEATURES-V1: processCountDelta stays neutral (0) until a full
            // 60 s of collector history exists; before that every live PID would
            // look "new" and peg the feature at its clamp.
            if (firstEverRefresh) { _historyStartTicks = nowTicks; _historyWarmed = true; }
            bool baselineEstablished = (nowTicks - _historyStartTicks) >= (long)(NEW_PROCESS_WINDOW_SECONDS * TICKS_PER_SECOND);
            snap.NewProcessesIn60s = baselineEstablished ? newIn60 : 0;
            return snap;
        }

        private static ProcessSnapshot EmptySnapshot(DateTime now)
        {
            ProcessSnapshot snap = new ProcessSnapshot();
            snap.Time = now;
            snap.EnumerationOk = false;
            snap.TopAttributedGrowth = 50.0; // neutral
            snap.Top10WorkingSetBytes = new double[10];
            snap.TopAttributedName = string.Empty;
            snap.RawTopName = string.Empty;
            return snap;
        }

        // =====================================================================
        //  Extras fill
        // =====================================================================

        private static void FillExtras(double[] v, SystemState s, ProcessSnapshot snap)
        {
            if (snap == null || !snap.EnumerationOk)
            {
                FillNeutralExtras(v);
                return;
            }

            // Denominator for "share of used RAM": prefer SystemState.UsedRamGB
            // (the engine's real measurement); fall back to the sum of all
            // process working sets as a documented proxy when the state lacks it.
            double usedBytes = 0.0;
            try
            {
                if (s.UsedRamGB > 0.0) usedBytes = s.UsedRamGB * (double)BYTES_PER_GB;
                else usedBytes = (double)snap.TotalWorkingSetBytes;
            }
            catch { usedBytes = 0.0; }

            double top1 = 0.0, top3 = 0.0, conc = 0.0;
            if (usedBytes > 0.0 && snap.Top10WorkingSetBytes != null)
            {
                double[] t = snap.Top10WorkingSetBytes;
                top1 = Clamp(t[0] / usedBytes * 100.0, 0.0, 100.0);

                double sum3 = 0.0;
                int n3 = t.Length < 3 ? t.Length : 3;
                for (int i = 0; i < n3; i++) sum3 += t[i];
                top3 = Clamp(sum3 / usedBytes * 100.0, 0.0, 100.0);

                double hhi = 0.0; // Herfindahl over the top-10 attributed processes
                for (int i = 0; i < t.Length; i++)
                {
                    double share = t[i] / usedBytes;
                    hhi += share * share;
                }
                conc = Clamp(hhi * 100.0, 0.0, 100.0);
            }

            v[IDX_TOP1_RAM_SHARE] = top1;
            v[IDX_TOP3_RAM_SHARE] = top3;
            v[IDX_RAM_CONCENTRATION] = conc;
            v[IDX_TOP_PROCESS_GROWTH] = snap.TopAttributedGrowth;
            v[IDX_TOTAL_THREADS] = Math.Min(100.0, (double)snap.TotalThreads / 10.0);
            v[IDX_TOTAL_HANDLES] = Math.Min(100.0, (double)snap.TotalHandles / 20.0);
            v[IDX_PROCESS_COUNT_DELTA] = Clamp((double)snap.NewProcessesIn60s, 0.0, 100.0);
            v[IDX_TOP_IS_GAME] = snap.TopAttributedIsGame ? 1.0 : 0.0;
            v[IDX_TOP_IS_SYSTEM] = snap.RawTopIsSystem ? 1.0 : 0.0;
            v[IDX_PAGE_FAULTS_DELTA] = 0.0; // PROCFEATURES-V1: reserved — P/Invoke skipped by decision (see log)
        }

        private static void FillNeutralExtras(double[] v)
        {
            for (int i = BaseFeatureCount; i < v.Length; i++) v[i] = 0.0;
            v[IDX_TOP_PROCESS_GROWTH] = 50.0; // 50 = no change
        }

        // =====================================================================
        //  Sanitization / helpers
        // =====================================================================

        // PROCFEATURES-V1: every element must be finite. Non-finite -> documented
        // neutral (50 for the growth feature, 0 everywhere else).
        private static void Sanitize(double[] v)
        {
            for (int i = 0; i < v.Length; i++)
            {
                double x = v[i];
                if (double.IsNaN(x) || double.IsInfinity(x)) v[i] = (i == IDX_TOP_PROCESS_GROWTH) ? 50.0 : 0.0;
            }
        }

        private static double Clamp(double x, double lo, double hi)
        {
            if (double.IsNaN(x)) return lo;
            return x < lo ? lo : (x > hi ? hi : x);
        }

        // =====================================================================
        //  Local mirrors of SmartAgent classification knowledge.
        //  Deliberately COPIED (not referenced) so this collector stays
        //  self-contained; keep in sync when SmartAgent's tables change.
        // =====================================================================

        // PROCFEATURES-V1: verbatim mirror of SmartAgent.SYSTEM_PROCESSES (SmartAgent.cs:80)
        private static readonly HashSet<string> SYSTEM_PROCESSES = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "explorer", "csrss", "smss", "wininit", "winlogon", "services", "lsass", "svchost",
            "dwm", "runtimebroker", "searchapp", "shellexperiencehost", "systemsettings",
            "lockapp", "widgets", "textinputhost", "sihost", "taskhostw", "dllhost", "conhost",
            "fontdrvhost", "ctfmon", "sppsrv", "wlms", "securityhealth", "audiodg", "spoolsv",
            "securityhealthsystray", "taskmgr", "clearwin"
        };

        // PROCFEATURES-V1: mirror of SmartAgent.KNOWN_GAMES (SmartAgent.cs:107-132)
        private static readonly HashSet<string> GAME_NAMES = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "csgo", "cs2", "counter-strike", "valorant", "fortnite", "fortniteclient-win64-shipping",
            "leagueoflegends", "lolclient", "league", "dota2", "dota", "apexlegends", "r5apex",
            "pubg", "tesseract", "minecraft", "javaw", "wow", "worldofwarcraft", "warcraft",
            "overwatch", "overwatch2", "diablo", "diabloiv", "d4", "eldenring", "cyberpunk2077",
            "witcher3", "gta5", "gtaiv", "rdr2", "reddeadredemption2", "battlefield", "bfv",
            "bf1", "bf2042", "cod", "codmw", "modernwarfare", "warzone", "blackops",
            "destiny2", "warframe", "warface", "rocketleague", "fifa", "fifa24",
            "fifa25", "nba2k", "nba2k24", "madden", "elden", "sekiro", "dark souls", "dark souls iii",
            "assassin's creed", "far cry", "watch dogs", "watchdogs", "tomb raider", "hitman",
            "resident evil", "remnant", "monsterhunter", "monster hunter", "skyrim", "fallout",
            "fallout 4", "fallout76", "stardew", "terraria", "rust", "dayz", "arksurvivalevolved",
            "ark survival", "palworld", "valheim", "cs2.exe", "halo", "haloinfinite", "forza",
            "forzahorizon", "flight simulator", "msfs", "xplane", "gta", "gaming", "minecraftlauncher",
            "leagueclient", "genshin", "genshinimpact", "honkai", "starrail", "zenless",
            "lost ark", "lostark", "pathofexile", "poe", "poe2", "northstar", "apec", "brawlhalla",
            // Android/mobile game emulators (Gameloop/Tencent, LDPlayer, BlueStacks, Nox, MEmu, MuMu)
            "qmemulator", "qmemulatorheadless", "qmemulatorservice", "qqpcgameproxy", "qmplayer",
            "qmplayerservice", "androidemulator", "androidemulatoren", "androidemulatorex", "androidprocess",
            "gameloop", "gameloopemulator", "gameloopvm", "gamelooplauncher", "glaboxheadless", "androwsfg",
            "aow_exe", "appmarket", "txgameassistant", "syzs_cbox", "txservice", "ldplayer", "ldboxheadless",
            "ld9boxheadless", "dnplayer", "hd-player", "hdplayer", "bstksvc", "noxvmhandle", "noxplayer",
            "memuheadless", "microvirt", "mumu", "mumunxmain", "mumunxdevice", "rendererdetector", "vkms", "smartgaga",
            // PUBG and Battle Royale PC/Mobile executables
            "tslgame", "tslgame_uc", "tslgame_zk", "pubglite", "execpubg", "pubgmobile", "bgmi"
        };

        // PROCFEATURES-V1: mirror of SmartAgent.GAME_INDICATORS (SmartAgent.cs:181).
        // Substring guard: indicators shorter than 3 chars ("r6") are skipped to
        // avoid false positives on generic names — a deliberate, documented tightening.
        private static readonly string[] GAME_INDICATORS =
        {
            "-dx", "-vk", "unity", "unreal", "ue4", "ue5", "cryengine", "gdi32", "opengl32", "vulkan",
            "r6", "warcraft3", "gothic", "gameloop", "aow_exe", "androws", "androidemulator",
            "androidprocess", "appmarket", "tslgame", "mumu", "ldplayer", "pubg", "battleground", "bgmi"
        };

        private static bool IsSystemProcess(string processName)
        {
            if (string.IsNullOrEmpty(processName)) return false;
            return SYSTEM_PROCESSES.Contains(processName);
        }

        private static bool IsGameProcessName(string processName)
        {
            if (string.IsNullOrEmpty(processName)) return false;
            if (GAME_NAMES.Contains(processName)) return true;
            for (int i = 0; i < GAME_INDICATORS.Length; i++)
            {
                string ind = GAME_INDICATORS[i];
                if (string.IsNullOrEmpty(ind) || ind.Length < 3) continue;
                if (processName.IndexOf(ind, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        // =====================================================================
        //  Internal data shapes
        // =====================================================================

        // PROCFEATURES-V1: one enumerated process (immutable scalars only)
        private struct ProcRec
        {
            public int Pid;
            public string Name;
            public long Ws;
            public int Threads;
            public int Handles;
            public double CpuMs;
        }

        // PROCFEATURES-V1: per-PID history row (working-set reference + growth)
        private sealed class ProcRow
        {
            public long RefWorkingSetBytes;
            public long RefTimeTicks;
            public double GrowthValue;      // 0-100, 50 = no change
            public long GrowthTimeTicks;
            // Retained per contract (per-PID prev tracking); unused by V1 features:
            public double PrevCpuMs;
            public int PrevHandles;
            public int PrevThreads;
        }

        // PROCFEATURES-V1: immutable published snapshot (reference-swap under lock)
        private sealed class ProcessSnapshot
        {
            public DateTime Time;
            public bool EnumerationOk;
            public int TotalCount;
            public long TotalThreads;
            public long TotalHandles;
            public long TotalWorkingSetBytes;
            public int AttributedCount;              // non-system processes
            public double[] Top10WorkingSetBytes;    // descending, zero-padded, non-system only
            public string TopAttributedName;
            public int TopAttributedPid;
            public double TopAttributedGrowth;       // 0-100, 50 = neutral
            public bool TopAttributedIsGame;
            public string RawTopName;                // top INCLUDING system processes
            public bool RawTopIsSystem;
            public int NewProcessesIn60s;
        }

        // =====================================================================
        //  Test hooks (internal — same assembly only; PROCFEATURES-V1)
        // =====================================================================

        /// <summary>Number of real Process.GetProcesses() enumerations performed (cache-reuse tests).</summary>
        internal static int DebugEnumerationCount { get { return Volatile.Read(ref _enumerationCount); } }

        /// <summary>Name of the current top attributed (non-system) process, "" when unknown.</summary>
        internal static string DebugTopAttributedProcessName
        {
            get { ProcessSnapshot s = _snapshot; return s != null ? (s.TopAttributedName ?? string.Empty) : string.Empty; }
        }

        /// <summary>Number of attributed (non-system) processes in the current snapshot.</summary>
        internal static int DebugAttributedProcessCount
        {
            get { ProcessSnapshot s = _snapshot; return s != null ? s.AttributedCount : 0; }
        }

        /// <summary>Clears the internal cache so tests start from a cold state.</summary>
        internal static void ResetCacheForTests()
        {
            lock (_refreshLock)
            {
                _snapshot = null;
                _firstSeen = new Dictionary<int, long>();
                _rows = new Dictionary<int, ProcRow>();
                _lastRefreshAttempt = DateTime.MinValue;
                _historyWarmed = false; // PROCFEATURES-V1: cold start again
                _historyStartTicks = 0;
            }
        }
    }
}
// PROCFEATURES-V1 END