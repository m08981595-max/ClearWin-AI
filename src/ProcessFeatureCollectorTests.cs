// PROCFEATURES-V1 ============================================================
// ProcessFeatureCollectorTests.cs — self-contained tests for the enriched
// process-feature collector (UPGRADE ITEM #2). Entry point: RunAll().
// Throws on first failure; prints "V ProcessFeatures: <name> <ms>" per test
// and a summary line at the end. Runtime is dominated by one 4 s sleep
// (real-process-table test) — total well under 45 s.
// PROCFEATURES-V1 ============================================================

using System;
using System.Diagnostics;

namespace ClearWin
{
    // PROCFEATURES-V1
    public static class ProcessFeatureCollectorTests
    {
        // Documented extras count (FIXES_FEATURES_LOG.md feature table):
        // 9 active process-level features + 1 reserved zero slot (pageFaultsDelta).
        private const int DocumentedExtraCount = 10;

        public static void RunAll()
        {
            Stopwatch total = Stopwatch.StartNew();
            int passed = 0;

            passed += RunOne("CollectShape", TestCollectShape);
            passed += RunOne("CountContract", TestCountContract);
            passed += RunOne("BaseSliceMatchesState", TestBaseSliceMatchesState);
            passed += RunOne("RealProcessTableAttribution", TestRealProcessTableAttribution);
            passed += RunOne("ThreadHandleTotalsSane", TestThreadHandleTotalsSane);
            passed += RunOne("CacheReuseWithin3s", TestCacheReuseWithin3s);
            passed += RunOne("FlagsBinaryAndSystemExclusion", TestFlagsBinaryAndSystemExclusion);
            passed += RunOne("NullAndDefaultStateNoThrow", TestNullAndDefaultStateNoThrow);

            total.Stop();
            Console.WriteLine("ProcessFeatures: " + passed + "/8 passed in " + total.ElapsedMilliseconds + "ms");
        }

        private static int RunOne(string name, Action test)
        {
            Stopwatch sw = Stopwatch.StartNew();
            test(); // any failure throws -> RunAll aborts on first failure (spec)
            sw.Stop();
            Console.WriteLine("V ProcessFeatures: " + name + " " + sw.ElapsedMilliseconds + "ms");
            return 1;
        }

        // ---------------------------------------------------------------------
        // (1) Collect returns exactly EnrichedFeatureCount finite values for a
        //     synthetic SystemState (all fields set) and for a defaults pass.
        // ---------------------------------------------------------------------
        private static void TestCollectShape()
        {
            ProcessFeatureCollector.ResetCacheForTests();

            SystemState s = new SystemState();
            s.CpuUsage = 42.0; s.RamUsage = 63.0; s.GpuUsage = 21.0; s.DiskUsage = 9.0;
            s.CpuTemp = 58.0; s.GpuTemp = 47.0; s.Fps = 120.0; s.Fps01Low = 88.0;
            s.FpsStability = 74.0; s.ProcessCount = 231; s.IsGame = true;
            s.IsCharging = false; s.BatteryLevel = 66.0;
            s.UsedRamGB = 7.5; s.TotalRamGB = 16.0; s.ActiveProcess = "game.exe";

            double[] v = ProcessFeatureCollector.Collect(s);
            Assert(v != null, "Collect returned null");
            Assert(v.Length == ProcessFeatureCollector.EnrichedFeatureCount,
                "length " + v.Length + " != EnrichedFeatureCount " + ProcessFeatureCollector.EnrichedFeatureCount);
            AssertAllFinite(v, "synthetic state");

            // Second pass: defaults / zero state
            double[] v2 = ProcessFeatureCollector.Collect(new SystemState());
            Assert(v2.Length == ProcessFeatureCollector.EnrichedFeatureCount, "defaults length mismatch");
            AssertAllFinite(v2, "default state");
        }

        // ---------------------------------------------------------------------
        // (2) EnrichedFeatureCount == BaseFeatureCount + documented extras.
        // ---------------------------------------------------------------------
        private static void TestCountContract()
        {
            Assert(ProcessFeatureCollector.BaseFeatureCount == 18,
                "BaseFeatureCount must be 18 (MLFeatureVector order), got " + ProcessFeatureCollector.BaseFeatureCount);
            Assert(ProcessFeatureCollector.EnrichedFeatureCount == ProcessFeatureCollector.BaseFeatureCount + DocumentedExtraCount,
                "EnrichedFeatureCount " + ProcessFeatureCollector.EnrichedFeatureCount +
                " != 18 + " + DocumentedExtraCount + " (see FIXES_FEATURES_LOG.md feature table)");
            Assert(ProcessFeatureCollector.EnrichedFeatureCount == 28,
                "EnrichedFeatureCount should be 28 in V1, got " + ProcessFeatureCollector.EnrichedFeatureCount);
        }

        // ---------------------------------------------------------------------
        // (3) Base-18 slice matches the input SystemState (spot-checks:
        //     CPU/RAM/GPU/disk/temps/fps/processCount/gaming/battery + time).
        // ---------------------------------------------------------------------
        private static void TestBaseSliceMatchesState()
        {
            SystemState s = new SystemState();
            s.CpuUsage = 37.5; s.RamUsage = 62.0; s.GpuUsage = 11.0; s.DiskUsage = 88.0;
            s.CpuTemp = 55.0; s.GpuTemp = 44.0; s.Fps = 144.0; s.Fps01Low = 90.0;
            s.FpsStability = 76.0; s.ProcessCount = 210; s.IsGame = true;
            s.IsCharging = false; s.BatteryLevel = 65.0;

            double[] v = ProcessFeatureCollector.Collect(s);

            AssertEq(v[0], 37.5, "CpuUsage");
            AssertEq(v[1], 62.0, "RamUsage");
            AssertEq(v[2], 11.0, "GpuUsage");
            AssertEq(v[3], 88.0, "DiskUsage");
            AssertEq(v[4], 55.0, "CpuTemp");
            AssertEq(v[5], 44.0, "GpuTemp");
            AssertEq(v[6], 144.0, "Fps");
            AssertEq(v[7], 90.0, "Fps01Low");
            AssertEq(v[8], 76.0, "FpsStability");
            AssertEq(v[9], 210.0, "ProcessCount");
            AssertRange(v[10], 0.0, 24.0, "HourOfDay");
            AssertRange(v[11], 0.0, 60.0, "MinuteOfHour");
            AssertEq(v[12], 1.0, "IsGaming (IsGame=true)");
            AssertEq(v[13], 1.0, "IsOnBattery (IsCharging=false -> on battery)");
            AssertEq(v[14], 65.0, "BatteryLevel");
            // Trends: SystemState has no previous-state pair; BuildFV(s) semantics = 0.
            AssertEq(v[15], 0.0, "CpuTrend neutral");
            AssertEq(v[16], 0.0, "RamTrend neutral");
            AssertEq(v[17], 0.0, "TempTrend neutral");

            // Charging flips IsOnBattery to 0
            s.IsCharging = true;
            double[] v2 = ProcessFeatureCollector.Collect(s);
            AssertEq(v2[13], 0.0, "IsOnBattery (IsCharging=true -> 0)");
        }

        // ---------------------------------------------------------------------
        // (4) Top-RAM attribution against the REAL process table: collect twice
        //     4 s apart (forces a cache refresh), shares/concentration in range,
        //     at least one process attributed.
        // ---------------------------------------------------------------------
        private static void TestRealProcessTableAttribution()
        {
            ProcessFeatureCollector.ResetCacheForTests();

            SystemState s = new SystemState();
            s.CpuUsage = 20; s.RamUsage = 50; s.ProcessCount = 100;

            double[] v1 = ProcessFeatureCollector.Collect(s);
            Thread_Sleep(4000); // PROCFEATURES-V1: exceed the 3 s cache interval
            double[] v2 = ProcessFeatureCollector.Collect(s);

            AssertRange(v2[18], 0.0, 100.0, "top1RAMShare range");
            AssertRange(v2[19], 0.0, 100.0, "top3RAMShare range");
            AssertRange(v2[20], 0.0, 100.0, "ramConcentration range");
            Assert(v2[19] >= v2[18] - 0.0001, "top3RAMShare must be >= top1RAMShare");
            Assert(ProcessFeatureCollector.DebugAttributedProcessCount > 0,
                "expected at least one attributed (non-system) process on any real machine");
            Assert(v2[18] > 0.0, "top1RAMShare must be > 0 when processes are attributed and used RAM is known");
            // First pass also finite (cold-cache path exercised)
            AssertAllFinite(v1, "first collect (real table)");
        }

        // ---------------------------------------------------------------------
        // (5) Thread/handle totals are sane (> 0).
        // ---------------------------------------------------------------------
        private static void TestThreadHandleTotalsSane()
        {
            double[] v = ProcessFeatureCollector.Collect(new SystemState());
            Assert(v[22] > 0.0, "totalThreadCount feature must be > 0 (got " + v[22] + ")");
            Assert(v[23] > 0.0, "totalHandleCount feature must be > 0 (got " + v[23] + ")");
            AssertRange(v[22], 0.0, 100.0, "totalThreadCount range");
            AssertRange(v[23], 0.0, 100.0, "totalHandleCount range");
        }

        // ---------------------------------------------------------------------
        // (6) Repeated Collect calls within 3 s reuse the cache: the internal
        //     enumeration counter must not move between the calls.
        // ---------------------------------------------------------------------
        private static void TestCacheReuseWithin3s()
        {
            ProcessFeatureCollector.ResetCacheForTests();
            ProcessFeatureCollector.Collect(new SystemState()); // cold -> enumerates
            int before = ProcessFeatureCollector.DebugEnumerationCount;
            Assert(before > 0, "enumeration counter should have advanced after cold collect");

            ProcessFeatureCollector.Collect(new SystemState());
            ProcessFeatureCollector.Collect(new SystemState());
            int after = ProcessFeatureCollector.DebugEnumerationCount;

            Assert(after == before,
                "cache reuse broken: enumeration count moved from " + before + " to " + after + " within 3 s");
        }

        // ---------------------------------------------------------------------
        // (7) Game/system flags are 0/1 and explorer/dwm never appear as the
        //     top attributed (game-flagged) process.
        // ---------------------------------------------------------------------
        private static void TestFlagsBinaryAndSystemExclusion()
        {
            double[] v = ProcessFeatureCollector.Collect(new SystemState());

            Assert(v[25] == 0.0 || v[25] == 1.0, "topProcessIsGame must be 0/1, got " + v[25]);
            Assert(v[26] == 0.0 || v[26] == 1.0, "topProcessIsSystem must be 0/1, got " + v[26]);

            string topName = ProcessFeatureCollector.DebugTopAttributedProcessName ?? string.Empty;
            if (topName.Length > 0)
            {
                string lower = topName.ToLowerInvariant();
                Assert(lower != "explorer", "explorer must never be the attributed top process (system exclusion)");
                Assert(lower != "dwm", "dwm must never be the attributed top process (system exclusion)");
                // Names in the SYSTEM_PROCESSES mirror are excluded from attribution
                // by construction, so these can never be the attributed top.
                Assert(lower != "csrss" && lower != "svchost" && lower != "lsass" && lower != "services",
                    "mirrored system processes must never be attributed top: " + topName);
                // If the attributed top is explorer/dwm-named the game flag must be 0
                if (lower.IndexOf("explorer") >= 0 || lower.IndexOf("dwm") >= 0)
                    AssertEq(v[25], 0.0, "topProcessIsGame for explorer/dwm-like name");
            }
        }

        // ---------------------------------------------------------------------
        // (8) Null-ish SystemState (null reference and default struct values)
        //     does not throw and still yields the full finite vector.
        // ---------------------------------------------------------------------
        private static void TestNullAndDefaultStateNoThrow()
        {
            double[] vn = ProcessFeatureCollector.Collect(null);
            Assert(vn.Length == ProcessFeatureCollector.EnrichedFeatureCount, "null-state length mismatch");
            AssertAllFinite(vn, "null state");

            double[] vd = ProcessFeatureCollector.Collect(new SystemState());
            Assert(vd.Length == ProcessFeatureCollector.EnrichedFeatureCount, "default-state length mismatch");
            AssertAllFinite(vd, "default state");
        }

        // =====================================================================
        //  Assertion helpers (self-contained; no test-framework dependency)
        // =====================================================================

        private static void Thread_Sleep(int ms) { System.Threading.Thread.Sleep(ms); }

        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception("ProcessFeatures assertion failed: " + msg);
        }

        private static void AssertEq(double actual, double expected, string what)
        {
            if (Math.Abs(actual - expected) > 0.0001)
                throw new Exception("ProcessFeatures assertion failed: " + what +
                    " expected " + expected.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    " got " + actual.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        private static void AssertRange(double actual, double lo, double hi, string what)
        {
            if (double.IsNaN(actual) || actual < lo || actual > hi)
                throw new Exception("ProcessFeatures assertion failed: " + what +
                    " value " + actual.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    " outside [" + lo + ", " + hi + "]");
        }

        private static void AssertAllFinite(double[] v, string ctx)
        {
            for (int i = 0; i < v.Length; i++)
            {
                if (double.IsNaN(v[i]) || double.IsInfinity(v[i]))
                    throw new Exception("ProcessFeatures assertion failed: non-finite value at index " + i + " (" + ctx + ")");
            }
        }
    }
}
// PROCFEATURES-V1 END