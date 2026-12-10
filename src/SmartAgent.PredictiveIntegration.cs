// PREDICTOR-V1 =====================================================================
// SmartAgent.PredictiveIntegration.cs — partial-class integration of the GRU
// TimeSeriesPredictor into SmartAgent. ADDS ONLY: no existing file is edited;
// the lead wires a single call per tick:
//
//     agent.RunPredictiveIntegration(state);   // inside the tick loop
//     agent.PersistPredictiveModel();          // inside Stop() (optional but recommended)
//
// Contract (Agent B — src\ProcessFeatureCollector.cs, built in parallel):
//     public const int BaseFeatureCount = 18;
//     public static int EnrichedFeatureCount { get; }
//     public static double[] Collect(SystemState state);
// This partial consumes those symbols ONLY symbolically — the feature width is
// never hardcoded here.
//
// Behaviour:
//  * Ring buffer of the last 30 ticks of enriched features.
//  * Prediction every ~5s once the buffer is full -> cached for the UI/lead.
//  * Pending-observation queue: each predicted window is revisited when its
//    real 60s / 180s future arrives (read from the live SystemState) and fed
//    back through ObserveAndLearn (online learning).
//  * Auto-save every ~5 min to %LOCALAPPDATA%\ClearWin\agent\ts_predictor.dat
//    (+ on PersistPredictiveModel at Stop). Load is fail-closed via the
//    predictor's SHA256 sidecar check.
//  * ADVISORY ONLY: never triggers actions, never touches power/registry/
//    processes. A single INFO log line is emitted when ExhaustionRiskScore
//    crosses 0.7 (edge-triggered) so the decision layer/UI can surface it.
//  * Fully defensive: any exception disables the predictor for the session,
//    logs once, and the app continues unaffected (zero-mock, zero-risk).
// =============================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace ClearWin
{
    public partial class SmartAgent
    {
        // ---- PREDICTOR-V1 constants ----
        private const int TsSeqLen = 30;              // ring window length (ticks)
        private const double TsPredictIntervalSec = 5.0;
        private const double TsSaveIntervalSec = 300.0;
        private const double TsFeed60Sec = 60.0;
        private const double TsFeed180Sec = 180.0;
        private const double TsPruneSec = 210.0;      // drop pending obs past this age
        private const int TsPendingCap = 96;          // hard cap on queue length
        private const int TsSeedScenarios = 40;       // synthetic warm-start size
        private const double TsRiskLogThreshold = 0.7;

        // ---- PREDICTOR-V1 state (all guarded by _tsLock unless tick-thread-only;
        // RunPredictiveIntegration is called from the single tick thread, while
        // PersistPredictiveModel may be called from a shutdown thread) ----
        private readonly object _tsLock = new object();
        private TimeSeriesPredictor _tsPredictor;
        private double[,] _tsRing;          // [TsSeqLen, EnrichedFeatureCount]
        private int _tsRingFill;            // valid rows written so far (<= TsSeqLen)
        private int _tsRingHead;            // next write position (oldest row when full)
        private int _tsRingDim;             // feature width the ring was allocated with
        private DateTime _tsLastPredict = DateTime.MinValue;
        private DateTime _tsLastSave = DateTime.MinValue;
        private bool _tsDisabled;           // sticky session-disable on any failure
        private bool _tsRiskLogged;         // edge-trigger for the 0.7 crossing log
        // CLEANUP-20261210: removed unused _tsInitLogged field (CS0169).

        // Cached latest prediction (read by the public properties / UI).
        private double _tsPredRam60, _tsPredRam180, _tsPredCpu60, _tsPredTemp60, _tsPredScore;
        private bool _tsPredReady;

        // PREDICTOR-V1: one queued (windowSnapshot, capturedAt) awaiting its
        // realized future. Fed60/Fed180 mark which horizons were learned from.
        private sealed class TsPendingObs
        {
            public double[,] Window;
            public DateTime CapturedAt;
            public bool Fed60;
            public bool Fed180;
        }
        private readonly List<TsPendingObs> _tsPending = new List<TsPendingObs>();

        // =====================================================================
        // PREDICTOR-V1 public surface for the lead / UI
        // =====================================================================

        /// <summary>Predicted RAM usage % 60s ahead (0 until the first prediction).</summary>
        public double PredictedRam60s { get { return _tsPredReady ? _tsPredRam60 : 0.0; } }
        /// <summary>Predicted RAM usage % 180s ahead.</summary>
        public double PredictedRam180s { get { return _tsPredReady ? _tsPredRam180 : 0.0; } }
        /// <summary>Predicted CPU usage % 60s ahead.</summary>
        public double PredictedCpu60s { get { return _tsPredReady ? _tsPredCpu60 : 0.0; } }
        /// <summary>Predicted CPU temperature (C) 60s ahead.</summary>
        public double PredictedTemp60s { get { return _tsPredReady ? _tsPredTemp60 : 0.0; } }
        /// <summary>Normalized 0..1 exhaustion pressure from the predicted values.</summary>
        public double ExhaustionRiskScore { get { return _tsPredReady ? _tsPredScore : 0.0; } }
        /// <summary>True once a prediction has been produced this session.</summary>
        public bool PredictorReady { get { return _tsPredReady && !_tsDisabled; } }
        /// <summary>GRU parameter count (0 before first init).</summary>
        public int PredictorParamCount
        {
            get { lock (_tsLock) { return _tsPredictor != null ? _tsPredictor.ParamCount : 0; } }
        }
        /// <summary>True when the GRU has been warm-started/loaded/trained.</summary>
        public bool PredictorIsTrained
        {
            get { lock (_tsLock) { return _tsPredictor != null && _tsPredictor.IsTrained; } }
        }

        /// <summary>
        /// PREDICTOR-V1: single source of truth for the checkpoint path
        /// (mirrors MLModelFilePath): _dataDir when set (test sandbox aware),
        /// otherwise %LOCALAPPDATA%\ClearWin\agent\ts_predictor.dat.
        /// </summary>
        public string GetPredictorFilePath()
        {
            string dir = _dataDir;
            if (string.IsNullOrEmpty(dir))
                dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClearWin", "agent");
            return Path.Combine(dir, "ts_predictor.dat");
        }

        // =====================================================================
        // PREDICTOR-V1: the per-tick hook (lead calls this once per tick)
        // =====================================================================

        /// <summary>
        /// PREDICTOR-V1: main integration entry point. Called once per tick by
        /// the lead's one-line wiring. Never throws: any failure disables the
        /// predictor for the session and logs exactly once.
        /// </summary>
        public void RunPredictiveIntegration(SystemState state)
        {
            if (_tsDisabled || state == null) return;
            try
            {
                int dim = ProcessFeatureCollector.EnrichedFeatureCount;
                if (dim <= 0) return;

                EnsureTsPredictor(dim);
                if (_tsPredictor == null) return;

                double[] vec = ProcessFeatureCollector.Collect(state);
                if (vec == null || vec.Length != dim) return; // defensive: skip odd vectors
                for (int i = 0; i < dim; i++)
                {
                    if (double.IsNaN(vec[i]) || double.IsInfinity(vec[i])) vec[i] = 0.0;
                }
                PushTsRow(vec);

                DateTime now = DateTime.Now;

                // (3) Online learning: feed realized 60s/180s futures back.
                ProcessTsPending(now, state);

                // (2) Prediction cadence: every ~5s once the ring is full.
                if (_tsRingFill >= TsSeqLen && (now - _tsLastPredict).TotalSeconds >= TsPredictIntervalSec)
                {
                    double[,] window = SnapshotTsRing();
                    TimeSeriesPredictor.PredictionResult result = _tsPredictor.Predict(window);

                    _tsPredRam60 = result.Ram60s;
                    _tsPredRam180 = result.Ram180s;
                    _tsPredCpu60 = result.Cpu60s;
                    _tsPredTemp60 = result.Temp60s;
                    _tsPredScore = result.ExhaustionScore;
                    _tsPredReady = true;
                    _tsLastPredict = now;

                    // Queue the snapshot for its realized future.
                    lock (_tsPending)
                    {
                        _tsPending.Add(new TsPendingObs { Window = window, CapturedAt = now });
                        while (_tsPending.Count > TsPendingCap) _tsPending.RemoveAt(0);
                    }

                    // ADVISORY ONLY: one INFO line when the risk crosses 0.7.
                    if (_tsPredScore >= TsRiskLogThreshold && !_tsRiskLogged)
                    {
                        _tsRiskLogged = true;
                        string msg = string.Format(CultureInfo.InvariantCulture,
                            "PREDICTIVE (advisory): exhaustion risk {0:F2} - RAM60s={1:F1}%, RAM180s={2:F1}%, CPU60s={3:F1}%, Temp60s={4:F1}C. No action taken; surfaced for the decision layer/UI.",
                            _tsPredScore, _tsPredRam60, _tsPredRam180, _tsPredCpu60, _tsPredTemp60);
                        AddLog("INFO", "Predictor", msg);
                    }
                    else if (_tsPredScore < TsRiskLogThreshold)
                    {
                        _tsRiskLogged = false; // re-arm for the next crossing
                    }
                }

                // (4) Auto-save every ~5 min.
                if ((now - _tsLastSave).TotalSeconds >= TsSaveIntervalSec)
                {
                    SaveTsPredictor();
                    _tsLastSave = now;
                }
            }
            catch (Exception ex)
            {
                DisableTsPredictor(ex);
            }
        }

        /// <summary>
        /// PREDICTOR-V1: persist the GRU checkpoint. The lead should call this
        /// from SmartAgent.Stop() (one line) so the last session's learning is
        /// not lost; the 5-minute auto-save already covers long runs.
        /// </summary>
        public void PersistPredictiveModel()
        {
            try
            {
                if (_tsDisabled) return;
                SaveTsPredictor();
            }
            catch (Exception ex)
            {
                // Saving at shutdown must never break shutdown: log only.
                try { AddLog("WARN", "Predictor", "PersistPredictiveModel failed: " + ex.Message); }
                catch { }
                try { CWLog.Error("Predictor", ex); } catch { }
            }
        }

        // =====================================================================
        // PREDICTOR-V1: internals
        // =====================================================================

        private void EnsureTsPredictor(int dim)
        {
            lock (_tsLock)
            {
                if (_tsPredictor != null)
                {
                    // Feature width drift would invalidate the ring/predictor:
                    // disable defensively rather than feed mismatched shapes.
                    if (_tsRing != null && _tsRingDim != dim)
                    {
                        _tsPredictor = null;
                        _tsRing = null;
                        _tsRingFill = 0;
                        _tsRingHead = 0;
                        _tsPredReady = false;
                    }
                    else return;
                }

                var predictor = new TimeSeriesPredictor(dim, 24, TsSeqLen);
                string path = GetPredictorFilePath();
                bool loaded = false;
                if (File.Exists(path))
                {
                    try { loaded = predictor.Load(path); }
                    catch (Exception exLoad) { loaded = false; LogTsOnce("load threw: " + exLoad.Message); }
                }
                if (loaded)
                {
                    AddLog("INFO", "Predictor", string.Format(CultureInfo.InvariantCulture,
                        "GRU predictor loaded from checkpoint '{0}' ({1} params, trained={2}).",
                        path, predictor.ParamCount, predictor.IsTrained));
                }
                else
                {
                    // Fresh install (or fail-closed corrupt checkpoint): deterministic
                    // synthetic warm-start so predictions work from minute one.
                    predictor.SeedSyntheticTraining(TsSeedScenarios);
                    AddLog("INFO", "Predictor", string.Format(CultureInfo.InvariantCulture,
                        "GRU predictor warm-started on {0} synthetic scenarios ({1} params). Checkpoint path: {2}",
                        TsSeedScenarios, predictor.ParamCount, path));
                }
                _tsPredictor = predictor;
                _tsLastSave = DateTime.Now;
            }
        }

        private void PushTsRow(double[] vec)
        {
            int dim = vec.Length;
            if (_tsRing == null || _tsRingDim != dim)
            {
                _tsRing = new double[TsSeqLen, dim];
                _tsRingDim = dim;
                _tsRingFill = 0;
                _tsRingHead = 0;
            }
            for (int i = 0; i < dim; i++) _tsRing[_tsRingHead, i] = vec[i];
            _tsRingHead = (_tsRingHead + 1) % TsSeqLen;
            if (_tsRingFill < TsSeqLen) _tsRingFill++;
        }

        // Oldest -> newest snapshot of the full ring.
        private double[,] SnapshotTsRing()
        {
            int dim = _tsRingDim;
            var w = new double[TsSeqLen, dim];
            for (int t = 0; t < TsSeqLen; t++)
            {
                int src = (_tsRingHead + t) % TsSeqLen; // head is the oldest when full
                for (int i = 0; i < dim; i++) w[t, i] = _tsRing[src, i];
            }
            return w;
        }

        // PREDICTOR-V1: when a queued snapshot's real future has arrived, learn
        // from it. 60s mark: partial future {Ram, NaN, Cpu, Temp}; 180s mark:
        // full future. Values are read from the LIVE state (advisory inputs
        // only — nothing is acted upon).
        private void ProcessTsPending(DateTime now, SystemState state)
        {
            lock (_tsPending)
            {
                for (int i = _tsPending.Count - 1; i >= 0; i--)
                {
                    TsPendingObs p = _tsPending[i];
                    double age = (now - p.CapturedAt).TotalSeconds;
                    if (age > TsPruneSec) { _tsPending.RemoveAt(i); continue; }

                    TimeSeriesPredictor pred = _tsPredictor; // captured under _tsLock elsewhere
                    if (pred == null) continue;
                    try
                    {
                        if (!p.Fed60 && age >= TsFeed60Sec)
                        {
                            p.Fed60 = true;
                            pred.ObserveAndLearn(p.Window, new double[]
                            {
                                state.RamUsage, double.NaN, state.CpuUsage, state.CpuTemp
                            });
                        }
                        if (!p.Fed180 && age >= TsFeed180Sec)
                        {
                            p.Fed180 = true;
                            pred.ObserveAndLearn(p.Window, new double[]
                            {
                                state.RamUsage, state.RamUsage, state.CpuUsage, state.CpuTemp
                            });
                        }
                    }
                    catch (Exception exLearn)
                    {
                        // One bad observation must not kill the session predictor.
                        LogTsOnce("learn step skipped: " + exLearn.Message);
                    }
                }
            }
        }

        private void SaveTsPredictor()
        {
            TimeSeriesPredictor pred;
            lock (_tsLock) { pred = _tsPredictor; }
            if (pred == null) return;
            string path = GetPredictorFilePath();
            bool ok = pred.Save(path);
            if (!ok) LogTsOnce("checkpoint save returned false for '" + path + "'");
        }

        private bool _tsDisableLogged;
        private void DisableTsPredictor(Exception ex)
        {
            _tsDisabled = true;
            if (!_tsDisableLogged)
            {
                _tsDisableLogged = true;
                try
                {
                    AddLog("ERROR", "Predictor",
                        "Predictive integration disabled for this session (app unaffected): " +
                        (ex == null ? "unknown error" : ex.Message));
                }
                catch { }
                try { CWLog.Error("Predictor", ex); } catch { }
            }
        }

        private void LogTsOnce(string msg)
        {
            try { AddLog("WARN", "Predictor", msg); } catch { }
            try { CWLog.Warn("Predictor", msg); } catch { }
        }
    }
}
