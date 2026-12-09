using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Diagnostics;
using System.Threading;

namespace ClearWin
{
    // =====================================================================
    // CollectorProgram — headless drift-baseline collection (stage A4).
    //
    // WHAT THIS DOES
    // Runs a requested number of CONTROL windows through OutcomeProbe. A
    // control window is a measurement in which nothing is executed: it
    // samples the same ten metrics for the same pre/post durations as an
    // action window, so the recorded delta is the machine's natural drift.
    //
    // WHY ONLY CONTROLS
    // An action window is only meaningful when a real action was really
    // applied to the machine. The agent's actions change power plans, core
    // parking, process priorities, services and network settings. Running
    // those unattended to generate training data would mean reconfiguring
    // the user's system for the sake of a measurement. This tool does not
    // do that, and it does not pretend to: it collects exactly the half of
    // A4 that is safe, and reports plainly that the action half is absent.
    //
    // WHAT IS DELIBERATELY NOT MEASURED
    // No state provider is attached, so frame_time_ms and cpu_temp_c are
    // left unmeasured rather than invented. Those two come from the agent's
    // DXGI frame tracker and thermal sensors, which do not exist in a
    // headless process. A metric that is absent is recorded as absent;
    // the reward maths skips it by weight, so the remaining eight metrics
    // are simply renormalised.
    // =====================================================================
    internal static class CollectorProgram
    {
        private const int DEFAULT_WINDOWS = 15;

        private static int Main(string[] args)
        {
            int want = DEFAULT_WINDOWS;
            int preMs = 0;   // 0 => probe default (15 s)
            int postMs = 0;  // 0 => probe default (30 s)

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--windows" && i + 1 < args.Length)
                {
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out want) || want <= 0)
                    {
                        Console.Error.WriteLine("--windows expects a positive integer");
                        return 2;
                    }
                }
                else if (a == "--pre-ms" && i + 1 < args.Length)
                {
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out preMs) || preMs < 0)
                    {
                        Console.Error.WriteLine("--pre-ms expects a non-negative integer");
                        return 2;
                    }
                }
                else if (a == "--post-ms" && i + 1 < args.Length)
                {
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out postMs) || postMs < 0)
                    {
                        Console.Error.WriteLine("--post-ms expects a non-negative integer");
                        return 2;
                    }
                }
                else if (a == "--diag")
                {
                    return Diagnose();
                }
                else if (a == "--help" || a == "-h")
                {
                    PrintUsage();
                    return 0;
                }
                else
                {
                    Console.Error.WriteLine("unknown argument: " + a);
                    PrintUsage();
                    return 2;
                }
            }

            // The probe's own defaults are the contract the trainer expects.
            // Overriding them is for smoke tests only and is reported loudly,
            // because a short window yields a low-confidence record that the
            // UI and the trainer will both refuse to use.
            bool shortened = preMs > 0 || postMs > 0;

            Console.WriteLine("ClearWin drift-baseline collector");
            Console.WriteLine("  windows : " + want.ToString(CultureInfo.InvariantCulture));
            Console.WriteLine("  pre     : " + (preMs > 0 ? preMs + " ms (OVERRIDDEN)" : "probe default"));
            Console.WriteLine("  post    : " + (postMs > 0 ? postMs + " ms (OVERRIDDEN)" : "probe default"));
            if (shortened)
                Console.WriteLine("  WARNING : shortened windows produce low-confidence records");
            Console.WriteLine("  actions : NONE (control windows only; nothing is executed)");
            Console.WriteLine("  output  : " + Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ClearWin", "outcomes", "outcomes.jsonl"));
            Console.WriteLine();

            // Prime the sampler. The first Begin starts the sampler thread and
            // then refuses, because the rolling ring is still empty. Sleep one
            // full pre span so the ring holds a quiet pre window.
            int primeMs = preMs > 0 ? preMs : 15000;
            Console.WriteLine("priming sampler for " + primeMs + " ms...");
            OutcomeProbe.Capture();
            OutcomeProbe.BeginControl(preMs, postMs);
            Thread.Sleep(primeMs + 1500);

            int opened = 0;
            int refused = 0;
            var started = DateTime.UtcNow;

            for (int n = 0; n < want; n++)
            {
                string id = null;
                // A refusal is normal: the machine may not have been quiet for
                // a full pre span, or the previous window may still be closing.
                // Retry a bounded number of times rather than spinning forever.
                for (int attempt = 0; attempt < 40 && id == null; attempt++)
                {
                    id = OutcomeProbe.BeginControl(preMs, postMs);
                    if (id == null) Thread.Sleep(1000);
                }

                if (id == null)
                {
                    refused++;
                    Console.WriteLine("  [" + (n + 1) + "/" + want + "] REFUSED (machine never quiet long enough)");
                    continue;
                }

                opened++;
                Console.WriteLine("  [" + (n + 1) + "/" + want + "] control window " + id.Substring(0, 8) + " measuring...");

                // Wait for the post span to elapse and the record to be
                // appended, then for the machine to be quiet again.
                int waitMs = (postMs > 0 ? postMs : 30000) + 2500;
                Thread.Sleep(waitMs);
                Thread.Sleep(preMs > 0 ? preMs : 15000);
            }

            OutcomeProbe.Shutdown();

            double elapsedMin = (DateTime.UtcNow - started).TotalMinutes;
            Console.WriteLine();
            Console.WriteLine("collection finished in " + elapsedMin.ToString("F1", CultureInfo.InvariantCulture) + " min");
            Console.WriteLine("  windows opened  : " + opened);
            Console.WriteLine("  windows refused : " + refused);

            ReportFromDisk();
            return 0;
        }

        private static void PrintUsage()
        {
            Console.WriteLine();
            Console.WriteLine("usage: ClearWin.Collector.exe [--windows N] [--pre-ms MS] [--post-ms MS] [--diag]");
            Console.WriteLine();
            Console.WriteLine("  --windows N   number of control windows (default " + DEFAULT_WINDOWS + ")");
            Console.WriteLine("  --pre-ms MS   override pre window; smoke tests only");
            Console.WriteLine("  --post-ms MS  override post window; smoke tests only");
            Console.WriteLine("  --diag        read every counter once and print what came back");
            Console.WriteLine();
            Console.WriteLine("Control windows execute nothing. This tool never applies an agent action.");
        }

        // Reads each counter directly, bypassing the probe, and prints the raw
        // value plus any exception. This is how the "counters resolve but read
        // exactly 0" defect was isolated: the probe's Read() swallows every
        // exception and returns 0.0, so a failing counter is indistinguishable
        // from an idle one.
        private static int Diagnose()
        {
            Console.WriteLine("counter diagnostics");
            Console.WriteLine();

            var cats = new string[][]
            {
                new string[] { "Memory", "Page Faults/sec", "" },
                new string[] { "Processor", "% Processor Time", "_Total" },
                new string[] { "Processor", "% DPC Time", "_Total" },
                new string[] { "Processor", "% Interrupt Time", "_Total" },
                new string[] { "PhysicalDisk", "Current Disk Queue Length", "_Total" },
                new string[] { "System", "Context Switches/sec", "" }
            };

            foreach (var c in cats)
            {
                string label = c[0] + " / " + c[1] + (c[2].Length > 0 ? " / " + c[2] : "");
                try
                {
                    var pc = new PerformanceCounter(c[0], c[1], c[2]);
                    pc.NextValue();
                    Thread.Sleep(700);
                    float v = pc.NextValue();
                    Console.WriteLine("  OK    " + label + " = " + v.ToString("F4", CultureInfo.InvariantCulture));
                    pc.Dispose();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("  FAIL  " + label);
                    Console.WriteLine("        " + ex.GetType().Name + ": " + ex.Message);
                }
            }

            Console.WriteLine();
            Console.WriteLine("probe snapshot (OutcomeProbe.Capture)");
            var s = OutcomeProbe.Capture();
            for (int m = 0; m < OutcomeProbe.METRIC_COUNT; m++)
            {
                Console.WriteLine("  " + OutcomeProbe.MetricNames[m].PadRight(24)
                    + (s.Has[m] ? s.V[m].ToString("F4", CultureInfo.InvariantCulture) : "(absent)"));
            }

            Console.WriteLine();
            Console.WriteLine("probe snapshot, repeated (OutcomeProbe.Capture every 500 ms)");
            for (int i = 0; i < 5; i++)
            {
                var p = OutcomeProbe.Capture();
                Console.WriteLine("  read " + i
                    + "  cpu=" + (p.Has[OutcomeProbe.M_CPU_PCT] ? p.V[OutcomeProbe.M_CPU_PCT].ToString("F2", CultureInfo.InvariantCulture) : "absent")
                    + "  faults=" + (p.Has[OutcomeProbe.M_PAGE_FAULTS] ? p.V[OutcomeProbe.M_PAGE_FAULTS].ToString("F0", CultureInfo.InvariantCulture) : "absent")
                    + "  ctx=" + (p.Has[OutcomeProbe.M_CTX_SWITCHES] ? p.V[OutcomeProbe.M_CTX_SWITCHES].ToString("F0", CultureInfo.InvariantCulture) : "absent"));
                Thread.Sleep(500);
            }

            Console.WriteLine();
            Console.WriteLine("probe-style counter (primed with 60 ms, then read at 500 ms)");
            try
            {
                var pc = new PerformanceCounter("Processor", "% Processor Time", "_Total");
                pc.NextValue();
                Thread.Sleep(60);
                pc.NextValue();
                for (int i = 0; i < 5; i++)
                {
                    Thread.Sleep(500);
                    Console.WriteLine("  read " + i + " cpu=" + pc.NextValue().ToString("F2", CultureInfo.InvariantCulture));
                }
                pc.Dispose();
            }
            catch (Exception ex)
            {
                Console.WriteLine("  FAIL " + ex.GetType().Name + ": " + ex.Message);
            }
            return 0;
        }

        // Re-read what actually landed on disk. Reporting from the in-memory
        // counters would be reporting intent; the file is the only thing the
        // trainer and the UI will ever see.
        private static void ReportFromDisk()
        {
            List<OutcomeProbe.OutcomeRecord> recs;
            try { recs = OutcomeProbe.ReadRecordsFromDisk(); }
            catch (Exception ex)
            {
                Console.Error.WriteLine("could not read outcomes file: " + ex.Message);
                return;
            }

            if (recs == null || recs.Count == 0)
            {
                Console.WriteLine();
                Console.WriteLine("no records on disk");
                return;
            }

            int controls = 0, actions = 0;
            var byAction = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < recs.Count; i++)
            {
                var r = recs[i];
                if (r == null) continue;
                if (r.Kind == "control") controls++;
                else
                {
                    actions++;
                    int c;
                    byAction.TryGetValue(r.Action ?? "(none)", out c);
                    byAction[r.Action ?? "(none)"] = c + 1;
                }
            }

            Console.WriteLine();
            Console.WriteLine("outcomes.jsonl now holds " + recs.Count + " record(s)");
            Console.WriteLine("  control windows : " + controls);
            Console.WriteLine("  action windows  : " + actions);

            if (controls > 0)
            {
                var last = recs[recs.Count - 1];
                for (int i = recs.Count - 1; i >= 0; i--)
                    if (recs[i] != null && recs[i].Kind == "control") { last = recs[i]; break; }

                Console.WriteLine();
                Console.WriteLine("  latest control window");
                Console.WriteLine("    pre samples  : " + last.PreSamples);
                Console.WriteLine("    post samples : " + last.PostSamples);
                Console.WriteLine("    confidence   : " + last.Confidence.ToString("F2", CultureInfo.InvariantCulture));
                if (!string.IsNullOrEmpty(last.Note)) Console.WriteLine("    note         : " + last.Note);
            }

            if (actions == 0)
            {
                Console.WriteLine();
                Console.WriteLine("  No action windows exist. Drift baseline is usable;");
                Console.WriteLine("  reward data for training is NOT. See the stage A4 report.");
            }
        }
    }
}
