// PREDICTOR-V1 =====================================================================
// TimeSeriesPredictorTests.cs — self-contained tests for the GRU time-series
// predictor. House pattern: RunAll() throws on the first failure, prints
// "V TimeSeries: <name> <ms>" per passing test, ends with a summary.
// Total runtime target: < ~60s on a dev machine.
// =============================================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace ClearWin
{
    public static class TimeSeriesPredictorTests
    {
        // ---- PREDICTOR-V1 harness ----

        public static void RunAll()
        {
            Stopwatch total = Stopwatch.StartNew();
            int passed = 0;

            Run("DeterministicInit", TestDeterministicInit); passed++;
            Run("ParamCountFormula", TestParamCountFormula); passed++;
            Run("SyntheticWarmStartTracksRamp", TestSyntheticWarmStartTracksRamp); passed++;
            Run("OnlineLearningReducesLoss", TestOnlineLearningReducesLoss); passed++;
            Run("SaveLoadRoundTrip", TestSaveLoadRoundTrip); passed++;
            Run("CorruptedChecksumFailsClosed", TestCorruptedChecksumFailsClosed); passed++;
            Run("ZeroVarianceSafety", TestZeroVarianceSafety); passed++;
            Run("ThreadSafetySmoke", TestThreadSafetySmoke); passed++;

            total.Stop();
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "TimeSeries: {0}/8 passed in {1} ms", passed, total.ElapsedMilliseconds));
        }

        private static void Run(string name, Action test)
        {
            Stopwatch sw = Stopwatch.StartNew();
            try
            {
                test();
                sw.Stop();
                Console.WriteLine("V TimeSeries: " + name + " " + sw.ElapsedMilliseconds + "ms");
            }
            catch (Exception ex)
            {
                sw.Stop();
                Console.WriteLine("X TimeSeries: " + name + " " + ex.Message);
                throw; // first failure aborts the suite (house contract)
            }
        }

        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception(msg);
        }

        private static void AssertClose(double a, double b, double tol, string msg)
        {
            if (double.IsNaN(a) || double.IsInfinity(a) || Math.Abs(a - b) > tol)
                throw new Exception(msg + " (a=" + a.ToString("R", CultureInfo.InvariantCulture) +
                    ", b=" + b.ToString("R", CultureInfo.InvariantCulture) + ", tol=" +
                    tol.ToString(CultureInfo.InvariantCulture) + ")");
        }

        // ---- PREDICTOR-V1 window builders (deterministic) ----

        // Fixed pseudo-random window, reproducible from (seed, L, D).
        private static double[,] MakeWindow(int seed, int L, int D)
        {
            var rng = new Random(seed);
            var w = new double[L, D];
            for (int t = 0; t < L; t++)
                for (int i = 0; i < D; i++)
                    w[t, i] = rng.NextDouble() * 100.0;
            return w;
        }

        // Noise-free RAM ramp matching the training family-0 shape:
        // ram climbs (end-42) -> end over the window; cpu 25->45; temp 48->62.
        // Returns the window and the KNOWN future (same continuation rule the
        // synthetic trainer uses): {Ram60, Ram180, Cpu60, Temp60}.
        private static double[,] MakeRampWindow(double end, int L, int D, out double[] future)
        {
            double start = end - 42.0;
            double span = end - start;
            var w = new double[L, D];
            for (int t = 0; t < L; t++)
            {
                double p = L > 1 ? (double)t / (double)(L - 1) : 1.0;
                double ram = start + span * p;
                double cpu = 25.0 + 20.0 * p;
                double temp = 48.0 + 14.0 * p;
                for (int i = 0; i < D; i++) w[t, i] = 0.0;
                w[t, 0] = cpu;
                w[t, 1] = ram;
                w[t, 2] = cpu * 0.3;
                w[t, 3] = 20.0 + 10.0 * p;
                w[t, 4] = temp;
                w[t, 5] = temp * 0.8;
            }
            future = new double[]
            {
                Clamp(end + span * 0.15),
                Clamp(end + span * 0.35),
                Clamp(45.0 + 5.0),
                Clamp(62.0 + 3.0)
            };
            return w;
        }

        private static double Clamp(double v) { return v < 0 ? 0 : (v > 100 ? 100 : v); }

        private static bool AllFinite(TimeSeriesPredictor.PredictionResult r)
        {
            return !double.IsNaN(r.Ram60s) && !double.IsInfinity(r.Ram60s)
                && !double.IsNaN(r.Ram180s) && !double.IsInfinity(r.Ram180s)
                && !double.IsNaN(r.Cpu60s) && !double.IsInfinity(r.Cpu60s)
                && !double.IsNaN(r.Temp60s) && !double.IsInfinity(r.Temp60s)
                && !double.IsNaN(r.ExhaustionScore) && !double.IsInfinity(r.ExhaustionScore);
        }

        // ---- (1) deterministic init: same seed -> same predictions ----
        private static void TestDeterministicInit()
        {
            var w = MakeWindow(4242, 30, 28);
            var p1 = new TimeSeriesPredictor(28, 24, 30, 12345);
            var p2 = new TimeSeriesPredictor(28, 24, 30, 12345);
            var r1 = p1.Predict(w);
            var r2 = p2.Predict(w);
            AssertClose(r1.Ram60s, r2.Ram60s, 0.0, "Ram60s differs across same-seed instances");
            AssertClose(r1.Ram180s, r2.Ram180s, 0.0, "Ram180s differs across same-seed instances");
            AssertClose(r1.Cpu60s, r2.Cpu60s, 0.0, "Cpu60s differs across same-seed instances");
            AssertClose(r1.Temp60s, r2.Temp60s, 0.0, "Temp60s differs across same-seed instances");
            AssertClose(r1.ExhaustionScore, r2.ExhaustionScore, 0.0, "Score differs across same-seed instances");

            // A different seed must (with overwhelming probability) differ.
            var p3 = new TimeSeriesPredictor(28, 24, 30, 999);
            var r3 = p3.Predict(w);
            Assert(r1.Ram60s != r3.Ram60s || r1.Cpu60s != r3.Cpu60s,
                "Different seeds produced identical predictions (init not seed-dependent?)");
        }

        // ---- (2) ParamCount matches the formula for 28/24/30 ----
        private static void TestParamCountFormula()
        {
            var p = new TimeSeriesPredictor(28, 24, 30);
            int expected = 3 * (28 * 24 + 24 * 24 + 24) + 24 * 4 + 4; // 3816 + 100 = 3916
            Assert(p.ParamCount == expected,
                "ParamCount=" + p.ParamCount + " expected=" + expected);
            // Formula must also hold for other shapes.
            var q = new TimeSeriesPredictor(6, 8, 10);
            int expectedQ = 3 * (6 * 8 + 8 * 8 + 8) + 8 * 4 + 4;
            Assert(q.ParamCount == expectedQ, "ParamCount=" + q.ParamCount + " expected=" + expectedQ);
        }

        // ---- (3) warm-start tracks a held-out RAM ramp within +/-12pp and the
        //         ExhaustionScore rises monotonically as the ramp nears 90% ----
        private static void TestSyntheticWarmStartTracksRamp()
        {
            var p = new TimeSeriesPredictor(28, 24, 30, 12345);
            p.SeedSyntheticTraining(40);
            Assert(p.IsTrained, "Predictor not trained after SeedSyntheticTraining");

            // Held-out ramp ending near exhaustion (94% 60s-ahead truth).
            double[] future;
            var w = MakeRampWindow(88.0, 30, 28, out future);
            var r = p.Predict(w);
            Assert(AllFinite(r), "Prediction not finite on ramp window");
            double true60 = future[0];
            Assert(Math.Abs(r.Ram60s - true60) <= 12.0,
                "Ram60s=" + r.Ram60s.ToString("F2", CultureInfo.InvariantCulture) +
                " deviates from truth " + true60.ToString("F2", CultureInfo.InvariantCulture) + " by more than 12pp");

            // Monotonic exhaustion score as the ramp endpoint approaches 90%.
            double[] f70, f80, f90;
            var r70 = p.Predict(MakeRampWindow(70.0, 30, 28, out f70));
            var r80 = p.Predict(MakeRampWindow(80.0, 30, 28, out f80));
            var r90 = p.Predict(MakeRampWindow(90.0, 30, 28, out f90));
            Assert(AllFinite(r70) && AllFinite(r80) && AllFinite(r90), "Non-finite score on monotonicity ramps");
            const double tol = 0.02; // small tolerance for SGD noise
            Assert(r70.ExhaustionScore <= r80.ExhaustionScore + tol,
                "Score not monotonic: 70-ramp=" + r70.ExhaustionScore.ToString("F3", CultureInfo.InvariantCulture) +
                " > 80-ramp=" + r80.ExhaustionScore.ToString("F3", CultureInfo.InvariantCulture));
            Assert(r80.ExhaustionScore <= r90.ExhaustionScore + tol,
                "Score not monotonic: 80-ramp=" + r80.ExhaustionScore.ToString("F3", CultureInfo.InvariantCulture) +
                " > 90-ramp=" + r90.ExhaustionScore.ToString("F3", CultureInfo.InvariantCulture));
            // And the high ramp must actually look dangerous.
            Assert(r90.ExhaustionScore >= 0.5,
                "90-ramp exhaustion score too low: " + r90.ExhaustionScore.ToString("F3", CultureInfo.InvariantCulture));
        }

        // ---- (4) ObserveAndLearn reduces loss on a repeated pattern ----
        private static void TestOnlineLearningReducesLoss()
        {
            var p = new TimeSeriesPredictor(10, 12, 20, 777);
            double[] future;
            var w = MakeRampWindow(85.0, 20, 10, out future);

            double lossBefore = p.EvaluateLoss(w, future);
            for (int i = 0; i < 120; i++) p.ObserveAndLearn(w, future);
            double lossAfter = p.EvaluateLoss(w, future);

            Assert(!double.IsNaN(lossBefore) && !double.IsNaN(lossAfter), "Loss became NaN during learning");
            Assert(lossAfter < lossBefore,
                "Loss did not decrease: before=" + lossBefore.ToString("F3", CultureInfo.InvariantCulture) +
                " after=" + lossAfter.ToString("F3", CultureInfo.InvariantCulture));
        }

        // ---- (5) Save -> Load -> Predict identical (1e-9) ----
        private static void TestSaveLoadRoundTrip()
        {
            string path = Path.Combine(Path.GetTempPath(), "cw_ts_roundtrip_" + Guid.NewGuid().ToString("N") + ".dat");
            try
            {
                var p1 = new TimeSeriesPredictor(12, 16, 20, 31337);
                p1.SeedSyntheticTraining(6, 10); // quick warm-start so weights are non-trivial
                Assert(p1.Save(path), "Save failed");
                Assert(File.Exists(path) && File.Exists(path + ".sha"), "Checkpoint or sidecar missing after save");

                var p2 = new TimeSeriesPredictor(12, 16, 20, 999); // different seed: load must overwrite
                Assert(p2.Load(path), "Load of a valid checkpoint failed");
                Assert(p2.IsTrained == p1.IsTrained, "IsTrained not preserved across round trip");

                double[] future;
                var w = MakeRampWindow(75.0, 20, 12, out future);
                var r1 = p1.Predict(w);
                var r2 = p2.Predict(w);
                AssertClose(r1.Ram60s, r2.Ram60s, 1e-9, "Ram60s not identical after round trip");
                AssertClose(r1.Ram180s, r2.Ram180s, 1e-9, "Ram180s not identical after round trip");
                AssertClose(r1.Cpu60s, r2.Cpu60s, 1e-9, "Cpu60s not identical after round trip");
                AssertClose(r1.Temp60s, r2.Temp60s, 1e-9, "Temp60s not identical after round trip");
                AssertClose(r1.ExhaustionScore, r2.ExhaustionScore, 1e-9, "Score not identical after round trip");
            }
            finally
            {
                TryDelete(path); TryDelete(path + ".sha");
            }
        }

        // ---- (6) corrupted .sha -> Load fails closed, no throw, untrained ----
        private static void TestCorruptedChecksumFailsClosed()
        {
            string path = Path.Combine(Path.GetTempPath(), "cw_ts_corrupt_" + Guid.NewGuid().ToString("N") + ".dat");
            try
            {
                var p1 = new TimeSeriesPredictor(10, 12, 20, 555);
                p1.SeedSyntheticTraining(4, 5);
                Assert(p1.Save(path), "Save failed");

                // Corrupt the sidecar.
                File.WriteAllText(path + ".sha", "DEADBEEF-CORRUPTED");

                var p2 = new TimeSeriesPredictor(10, 12, 20, 555);
                bool loaded = p2.Load(path); // must NOT throw
                Assert(!loaded, "Load accepted a checkpoint with a corrupted sidecar");
                Assert(!p2.IsTrained, "Failed-closed load left the predictor marked trained");

                // Missing sidecar must also fail closed.
                TryDelete(path + ".sha");
                var p3 = new TimeSeriesPredictor(10, 12, 20, 555);
                Assert(!p3.Load(path), "Load accepted a checkpoint with a missing sidecar");

                // Nonexistent file: false, no throw.
                Assert(!p3.Load(path + ".nope"), "Load of a missing file should return false");

                // The original instance is untouched and still usable.
                double[] future;
                var w = MakeRampWindow(60.0, 20, 10, out future);
                var r = p1.Predict(w);
                Assert(AllFinite(r), "Original predictor broke after failed loads");
            }
            finally
            {
                TryDelete(path); TryDelete(path + ".sha");
            }
        }

        // ---- (7) normalization handles constant/zero-variance features ----
        private static void TestZeroVarianceSafety()
        {
            var p = new TimeSeriesPredictor(8, 10, 15, 2024);

            // All-constant window (zero variance on every feature).
            var wc = new double[15, 8];
            for (int t = 0; t < 15; t++)
                for (int i = 0; i < 8; i++)
                    wc[t, i] = (i == 1) ? 60.0 : (i == 0 ? 30.0 : 0.0);
            var rc = p.Predict(wc);
            Assert(AllFinite(rc), "Constant-feature window produced non-finite prediction");

            // All-zero window.
            var wz = new double[15, 8];
            var rz = p.Predict(wz);
            Assert(AllFinite(rz), "Zero-feature window produced non-finite prediction");

            // Learn once on the constant window, then predict again.
            double[] future = new double[] { 62.0, 63.0, 31.0, 50.0 };
            p.ObserveAndLearn(wc, future);
            var rc2 = p.Predict(wc);
            Assert(AllFinite(rc2), "Constant-feature window produced non-finite prediction after learning");
        }

        // ---- (8) thread-safety smoke: 4 threads x 500 calls ----
        private static void TestThreadSafetySmoke()
        {
            var p = new TimeSeriesPredictor(6, 8, 10, 8080);
            var w = MakeWindow(31, 10, 6);
            double[] future = new double[] { 70.0, 75.0, 50.0, 60.0 };

            var errors = new List<Exception>();
            var errLock = new object();
            var threads = new Thread[4];
            for (int ti = 0; ti < 4; ti++)
            {
                threads[ti] = new Thread(delegate()
                {
                    try
                    {
                        for (int i = 0; i < 500; i++)
                        {
                            if ((i & 1) == 0)
                            {
                                var r = p.Predict(w);
                                if (!AllFinite(r))
                                    throw new Exception("Non-finite prediction on thread " + Thread.CurrentThread.ManagedThreadId);
                            }
                            else
                            {
                                p.ObserveAndLearn(w, future);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        lock (errLock) { errors.Add(ex); }
                    }
                });
            }
            for (int ti = 0; ti < 4; ti++) threads[ti].Start();
            for (int ti = 0; ti < 4; ti++) threads[ti].Join();

            Assert(errors.Count == 0,
                errors.Count > 0 ? ("Thread failures: " + errors[0].Message) : "unknown");
            var rf = p.Predict(w);
            Assert(AllFinite(rf), "Final prediction after concurrent load is not finite");
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
