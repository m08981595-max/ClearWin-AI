// PREDICTOR-V1 =====================================================================
// TimeSeriesPredictor.cs — lightweight GRU time-series engine for predictive
// resource-exhaustion forecasting (RAM/CPU/temp, 60s and 180s ahead).
//
// UPGRADE ITEM #1 from REVIEW_V2_PERFORMANCE roadmap: move ClearWin from
// reactive to predictive. This file COMPLEMENTS the existing linear forecast
// (SmartAgent.PredictNext / _predictBuffer) — it does not replace it.
//
// Design notes (house style follows SmartAgent.MLModel.cs):
//  * Weights are flattened double[] arrays, He-style uniform initialization,
//    fully deterministic from the ctor seed (single Random instance).
//  * GRU cell (standard, Cho et al. 2014):
//        z = sigmoid(Wz.x + Uz.h + bz)
//        r = sigmoid(Wr.x + Ur.h + br)
//        n = tanh(Wn.x + Un.(r*h) + bn)
//        h'= (1-z).*n + z*h
//  * Head: linear hiddenDim -> 4 outputs (Ram60s, Ram180s, Cpu60s, Temp60s),
//    reported through sigmoid*100 (percent-scale targets).
//  * Internal online z-score normalization per feature (running mean/std with
//    counts, like RunningNormalizer). Feature ranges are NEVER assumed.
//  * ObserveAndLearn: BPTT through the whole sequence with plain online SGD
//    (lr = 0.005, per-element gradient clip +/-1.0). Loss is percent-scale MSE
//    on the 4 outputs (targets in percent); the clip keeps early steps as
//    well-conditioned sign-SGD so lr=0.005 is stable on 0..100 targets.
//  * Save/Load: versioned text format "#V1|inputDim|hiddenDim|seqLen|paramCount"
//    + SHA256 sidecar (.sha). FAIL CLOSED on checksum mismatch / missing
//    sidecar / dimension mismatch (defaults kept, warning logged) — follows
//    the REVIEW_V2_DATA_PERSISTENCE recommendation.
//  * Thread-safe: every public entry point takes the instance lock (the app
//    calls from the tick thread and from training/save paths).
//
// NOTE on naming: ClearWin.PredictionResult (class in AgentModels.cs) already
// exists, so the GRU result is a NESTED struct: TimeSeriesPredictor.PredictionResult.
// =============================================================================
using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace ClearWin
{
    /// <summary>
    /// PREDICTOR-V1: sealed, standalone, unit-testable GRU predictor.
    /// No SmartAgent dependency — only System/Math/IO.
    /// </summary>
    public sealed class TimeSeriesPredictor
    {
        // ---- PREDICTOR-V1 result struct (nested: avoids collision with the
        // existing ClearWin.PredictionResult class in AgentModels.cs) ----
        public struct PredictionResult
        {
            public double Ram60s;         // predicted RAM usage % 60s ahead
            public double Ram180s;        // predicted RAM usage % 180s ahead
            public double Cpu60s;         // predicted CPU usage % 60s ahead
            public double Temp60s;        // predicted CPU temp (C) 60s ahead
            public double ExhaustionScore; // 0..1 normalized exhaustion pressure
            public bool IsConfident;      // trained + enough normalization history
        }

        // PREDICTOR-V1 tuning constants
        private const double LEARN_RATE = 0.005;      // online SGD step
        private const double GRAD_CLIP = 1.0;         // per-element clip
        private const int SEED_EPOCHS = 80;           // warm-start epochs (default)
        private const int MIN_CONFIDENT_SAMPLES = 20; // per-feature obs needed
        private const double NORM_STD_FLOOR = 1e-6;
        private const double NORM_CLAMP = 3.0;        // z clamp, house style
        private const string FILE_TAG = "#V1";

        private readonly object _lock = new object();
        private readonly int _inputDim, _hiddenDim, _seqLen;
        private readonly Random _rnd;

        // GRU weights (flattened, row-major: [inDim*hidden], [hidden*hidden])
        private double[] _Wz, _Uz, _bz;
        private double[] _Wr, _Ur, _br;
        private double[] _Wn, _Un, _bn;
        // Head: hidden -> 4
        private double[] _Wh, _bh;

        // Online z-score normalization state (running mean/std/count per feature)
        private double[] _nm, _ns;
        private int[] _nc;

        // Scratch buffers (reused; only touched under _lock)
        private double[] _xNorm;       // [inputDim] normalized current row
        private double[] _row;         // [inputDim] raw row scratch
        private double[] _h, _hp;      // [hiddenDim] current / previous hidden
        private double[] _z, _r, _nAct;
        private double[] _o;           // [4] head pre-activations

        // BPTT storage: per timestep z/r/nAct/hprev  [seqLen, hiddenDim]
        private double[,] _bZ, _bR, _bN, _bHp;
        private double[,] _bX;         // [seqLen, inputDim] normalized inputs

        // Gradient accumulators (same shapes as parameters)
        private double[] _gWz, _gUz, _gbz, _gWr, _gUr, _gbr, _gWn, _gUn, _gbn, _gWh, _gbh;
        // Backward scratch
        private double[] _dh, _dz, _dnpre, _du, _drpre, _do;

        private bool _isTrained;
        private long _learnSteps;
        private double _lastLoss;      // percent-scale MSE of last learn step

        /// <summary>PREDICTOR-V1: total trainable parameter count (GRU + head).</summary>
        public int ParamCount
        {
            get
            {
                // 3 gates * (Wx + Uh + bias) + head (W + bias)
                return 3 * (_inputDim * _hiddenDim + _hiddenDim * _hiddenDim + _hiddenDim)
                     + _hiddenDim * 4 + 4;
            }
        }

        public int InputDim { get { return _inputDim; } }
        public int HiddenDim { get { return _hiddenDim; } }
        public int SeqLen { get { return _seqLen; } }
        public bool IsTrained { get { lock (_lock) return _isTrained; } }
        public long LearnSteps { get { lock (_lock) return _learnSteps; } }
        public double LastLoss { get { lock (_lock) return _lastLoss; } }

        public TimeSeriesPredictor(int inputDim, int hiddenDim = 24, int seqLen = 30, int seed = 12345)
        {
            if (inputDim <= 0) throw new ArgumentOutOfRangeException("inputDim");
            if (hiddenDim <= 0) throw new ArgumentOutOfRangeException("hiddenDim");
            if (seqLen <= 0) throw new ArgumentOutOfRangeException("seqLen");
            _inputDim = inputDim; _hiddenDim = hiddenDim; _seqLen = seqLen;
            _rnd = new Random(seed);

            int H = hiddenDim, D = inputDim, L = seqLen;
            _Wz = new double[D * H]; _Uz = new double[H * H]; _bz = new double[H];
            _Wr = new double[D * H]; _Ur = new double[H * H]; _br = new double[H];
            _Wn = new double[D * H]; _Un = new double[H * H]; _bn = new double[H];
            _Wh = new double[H * 4]; _bh = new double[4];

            _nm = new double[D]; _ns = new double[D]; _nc = new int[D];
            // Neutral priors: mean 0, std 1, count 0 — no range assumptions.
            for (int i = 0; i < D; i++) { _nm[i] = 0.0; _ns[i] = 1.0; }

            _xNorm = new double[D]; _row = new double[D];
            _h = new double[H]; _hp = new double[H];
            _z = new double[H]; _r = new double[H]; _nAct = new double[H];
            _o = new double[4];

            _bZ = new double[L, H]; _bR = new double[L, H]; _bN = new double[L, H]; _bHp = new double[L, H];
            _bX = new double[L, D];

            _gWz = new double[D * H]; _gUz = new double[H * H]; _gbz = new double[H];
            _gWr = new double[D * H]; _gUr = new double[H * H]; _gbr = new double[H];
            _gWn = new double[D * H]; _gUn = new double[H * H]; _gbn = new double[H];
            _gWh = new double[H * 4]; _gbh = new double[4];
            _dh = new double[H]; _dz = new double[H]; _dnpre = new double[H];
            _du = new double[H]; _drpre = new double[H]; _do = new double[4];

            InitWeightsHe();
        }

        // PREDICTOR-V1: He-style uniform init, deterministic via _rnd (house style
        // mirrors MLNeuralNetwork: uniform(-1,1) * sqrt(2/fanIn)). Biases zero.
        private void InitWeightsHe()
        {
            double sz = Math.Sqrt(2.0 / _inputDim);
            double sh = Math.Sqrt(2.0 / _hiddenDim);
            for (int i = 0; i < _Wz.Length; i++)
            {
                _Wz[i] = (_rnd.NextDouble() * 2 - 1) * sz;
                _Wr[i] = (_rnd.NextDouble() * 2 - 1) * sz;
                _Wn[i] = (_rnd.NextDouble() * 2 - 1) * sz;
            }
            for (int i = 0; i < _Uz.Length; i++)
            {
                _Uz[i] = (_rnd.NextDouble() * 2 - 1) * sh;
                _Ur[i] = (_rnd.NextDouble() * 2 - 1) * sh;
                _Un[i] = (_rnd.NextDouble() * 2 - 1) * sh;
            }
            for (int i = 0; i < _Wh.Length; i++) _Wh[i] = (_rnd.NextDouble() * 2 - 1) * sh;
            for (int i = 0; i < _bz.Length; i++) { _bz[i] = 0.0; _br[i] = 0.0; _bn[i] = 0.0; }
            for (int i = 0; i < 4; i++) _bh[i] = 0.0;
        }

        private static double Sigmoid(double x)
        {
            if (double.IsNaN(x)) return 0.5;
            if (x < -500) return 0;
            if (x > 500) return 1;
            return 1.0 / (1.0 + Math.Exp(-x));
        }

        private static double Clamp01(double v) { return v < 0 ? 0 : (v > 1 ? 1 : v); }
        private static double ClampPct(double v) { return v < 0 ? 0 : (v > 100 ? 100 : v); }

        // PREDICTOR-V1: online z-score normalization.
        // updateStats=true folds the raw vector into the running mean/std/count
        // (call ONCE per new observation, never repeatedly over the same row —
        // house RunningNormalizer.Observe contract). Returns the normalized,
        // clamped values in _xNorm; non-finite inputs become 0.
        private void NormalizeRow(double[] raw, bool updateStats)
        {
            int D = _inputDim;
            double[] n = _xNorm;
            for (int i = 0; i < D; i++)
            {
                double v = (raw != null && i < raw.Length) ? raw[i] : 0.0;
                if (double.IsNaN(v) || double.IsInfinity(v)) v = 0.0;
                if (updateStats)
                {
                    _nc[i]++;
                    double d = v - _nm[i];
                    _nm[i] += d / _nc[i];
                    double d2 = v - _nm[i];
                    if (_nc[i] > 1)
                        _ns[i] = Math.Max(0.01, Math.Sqrt((_ns[i] * _ns[i] * (_nc[i] - 1) + d * d2) / _nc[i]));
                    // NOTE: std floor 0.01 keeps constant/zero-variance features
                    // harmless: they normalize to ~0 instead of NaN.
                }
                double z = _ns[i] > NORM_STD_FLOOR ? (v - _nm[i]) / _ns[i] : 0.0;
                if (double.IsNaN(z) || double.IsInfinity(z)) z = 0.0;
                n[i] = z > NORM_CLAMP ? NORM_CLAMP : (z < -NORM_CLAMP ? -NORM_CLAMP : z);
            }
        }

        // PREDICTOR-V1: GRU forward over one normalized row (in _xNorm);
        // h updated in place. When storeForBptt, z/r/nAct/hprev/x are recorded
        // at timestep t for the backward pass.
        private void GruStep(int t, bool storeForBptt)
        {
            int D = _inputDim, H = _hiddenDim;
            double[] x = _xNorm;
            double[] z = _z, r = _r, nAct = _nAct, h = _h, hp = _hp;

            // z gate
            for (int a = 0; a < H; a++)
            {
                double s = _bz[a];
                for (int i = 0; i < D; i++) s += x[i] * _Wz[i * H + a];
                for (int b = 0; b < H; b++) s += h[b] * _Uz[b * H + a];
                z[a] = Sigmoid(s);
            }
            // r gate
            for (int a = 0; a < H; a++)
            {
                double s = _br[a];
                for (int i = 0; i < D; i++) s += x[i] * _Wr[i * H + a];
                for (int b = 0; b < H; b++) s += h[b] * _Ur[b * H + a];
                r[a] = Sigmoid(s);
            }
            // candidate n = tanh(Wn.x + Un.(r*h) + bn)
            for (int a = 0; a < H; a++)
            {
                double s = _bn[a];
                for (int i = 0; i < D; i++) s += x[i] * _Wn[i * H + a];
                for (int b = 0; b < H; b++) s += (r[b] * h[b]) * _Un[b * H + a];
                nAct[a] = Math.Tanh(s);
            }
            // h' = (1-z).*n + z.*h
            for (int a = 0; a < H; a++)
            {
                hp[a] = h[a];
                h[a] = (1.0 - z[a]) * nAct[a] + z[a] * h[a];
            }

            if (storeForBptt)
            {
                for (int i = 0; i < D; i++) _bX[t, i] = x[i];
                for (int a = 0; a < H; a++)
                {
                    _bZ[t, a] = z[a];
                    _bR[t, a] = r[a];
                    _bN[t, a] = nAct[a];
                    _bHp[t, a] = hp[a];
                }
            }
        }

        // PREDICTOR-V1: head forward from current h; fills _o (pre-activations).
        private void HeadForward()
        {
            int H = _hiddenDim;
            for (int k = 0; k < 4; k++)
            {
                double s = _bh[k];
                for (int a = 0; a < H; a++) s += _h[a] * _Wh[a * 4 + k];
                _o[k] = s;
            }
        }

        // Copies window row t into the _row scratch (caller then normalizes).
        private void LoadRow(double[,] window, int t)
        {
            for (int i = 0; i < _inputDim; i++) _row[i] = window[t, i];
        }

        private void ValidateWindow(double[,] window, string paramName)
        {
            if (window == null) throw new ArgumentNullException(paramName);
            if (window.GetLength(0) != _seqLen || window.GetLength(1) != _inputDim)
                throw new ArgumentException(string.Format(CultureInfo.InvariantCulture,
                    "Window must be [{0},{1}], got [{2},{3}].", _seqLen, _inputDim,
                    window.GetLength(0), window.GetLength(1)), paramName);
        }

        private void ValidateFuture(double[] actualFuture4)
        {
            if (actualFuture4 == null || actualFuture4.Length < 4)
                throw new ArgumentException("actualFuture4 must have 4 entries: {Ram60s, Ram180s, Cpu60s, Temp60s}.", "actualFuture4");
        }

        /// <summary>
        /// PREDICTOR-V1: forecast 60s/180s ahead from a [seqLen, inputDim] window
        /// (oldest -> newest). Folds the newest row into the online normalizer
        /// (one observation per call — cadence-controlled by the caller).
        /// </summary>
        public PredictionResult Predict(double[,] window)
        {
            lock (_lock)
            {
                ValidateWindow(window, "window");

                // Online normalization: newest row is the fresh observation.
                LoadRow(window, _seqLen - 1);
                NormalizeRow(_row, true);

                int H = _hiddenDim;
                for (int a = 0; a < H; a++) _h[a] = 0.0;
                for (int t = 0; t < _seqLen; t++)
                {
                    LoadRow(window, t);
                    NormalizeRow(_row, false);
                    GruStep(t, false);
                }
                HeadForward();

                var res = new PredictionResult();
                res.Ram60s = Sigmoid(_o[0]) * 100.0;
                res.Ram180s = Sigmoid(_o[1]) * 100.0;
                res.Cpu60s = Sigmoid(_o[2]) * 100.0;
                res.Temp60s = Sigmoid(_o[3]) * 100.0;
                // ExhaustionScore: max normalized predicted pressure in 0..1.
                // RAM pressure = max(60s,180s)/100; CPU = /100; temp mapped
                // 50C->0, 90C->1. All clamped, so the score is always finite.
                double pRam = Clamp01(Math.Max(res.Ram60s, res.Ram180s) / 100.0);
                double pCpu = Clamp01(res.Cpu60s / 100.0);
                double pTemp = Clamp01((res.Temp60s - 50.0) / 40.0);
                res.ExhaustionScore = Clamp01(Math.Max(pRam, Math.Max(pCpu, pTemp)));

                int minCount = int.MaxValue;
                for (int i = 0; i < _nc.Length; i++) if (_nc[i] < minCount) minCount = _nc[i];
                res.IsConfident = _isTrained && minCount >= MIN_CONFIDENT_SAMPLES;
                return res;
            }
        }

        /// <summary>
        /// PREDICTOR-V1: read-only loss evaluation (percent-scale MSE, mean over
        /// available targets) for a window/future pair. Never mutates weights or
        /// normalizer stats. actualFuture4 order: {Ram60s, Ram180s, Cpu60s,
        /// Temp60s}; NaN entries are skipped ("where available").
        /// </summary>
        public double EvaluateLoss(double[,] window, double[] actualFuture4)
        {
            lock (_lock)
            {
                ValidateWindow(window, "window");
                ValidateFuture(actualFuture4);

                int H = _hiddenDim;
                for (int a = 0; a < H; a++) _h[a] = 0.0;
                for (int t = 0; t < _seqLen; t++)
                {
                    LoadRow(window, t);
                    NormalizeRow(_row, false);
                    GruStep(t, false);
                }
                HeadForward();

                double loss = 0.0; int k = 0;
                for (int j = 0; j < 4; j++)
                {
                    double a = actualFuture4[j];
                    if (double.IsNaN(a) || double.IsInfinity(a)) continue;
                    double pred = Sigmoid(_o[j]) * 100.0;
                    double tgt = ClampPct(a);
                    double e = pred - tgt;
                    loss += e * e;
                    k++;
                }
                return k > 0 ? loss / k : 0.0;
            }
        }

        /// <summary>
        /// PREDICTOR-V1: online learning step — BPTT through the full sequence
        /// with SGD (lr 0.005, gradient clip +/-1.0). Call once per realized
        /// future (60s and/or 180s marks). NaN entries in actualFuture4 are
        /// skipped, so partial futures (60s only) are fine.
        /// </summary>
        public void ObserveAndLearn(double[,] window, double[] actualFuture4)
        {
            lock (_lock)
            {
                ValidateWindow(window, "window");
                ValidateFuture(actualFuture4);

                // Online normalization: newest row is the fresh observation.
                LoadRow(window, _seqLen - 1);
                NormalizeRow(_row, true);

                int L = _seqLen, H = _hiddenDim, D = _inputDim;

                // Zero accumulators.
                Array.Clear(_gWz, 0, _gWz.Length); Array.Clear(_gUz, 0, _gUz.Length); Array.Clear(_gbz, 0, _gbz.Length);
                Array.Clear(_gWr, 0, _gWr.Length); Array.Clear(_gUr, 0, _gUr.Length); Array.Clear(_gbr, 0, _gbr.Length);
                Array.Clear(_gWn, 0, _gWn.Length); Array.Clear(_gUn, 0, _gUn.Length); Array.Clear(_gbn, 0, _gbn.Length);
                Array.Clear(_gWh, 0, _gWh.Length); Array.Clear(_gbh, 0, _gbh.Length);

                // ---- Forward (store activations for BPTT) ----
                for (int a = 0; a < H; a++) _h[a] = 0.0;
                for (int t = 0; t < L; t++)
                {
                    LoadRow(window, t);
                    NormalizeRow(_row, false);
                    GruStep(t, true);
                }
                HeadForward();

                // ---- Output gradients: percent-scale MSE, mean over the
                // available (finite) targets. pred = sigmoid(o)*100, so
                // dL/do_j = 2*e_j/K * 100 * pf_j*(1-pf_j); the +/-1 clip then
                // turns early steps into well-conditioned sign-SGD, which is
                // exactly what makes lr=0.005 stable on percent targets.
                int kAvail = 0;
                for (int j = 0; j < 4; j++)
                {
                    double a = actualFuture4[j];
                    if (!double.IsNaN(a) && !double.IsInfinity(a)) kAvail++;
                }
                double invK = kAvail > 0 ? 1.0 / kAvail : 0.0;
                double loss = 0.0;
                for (int j = 0; j < 4; j++)
                {
                    double a = actualFuture4[j];
                    if (double.IsNaN(a) || double.IsInfinity(a)) { _do[j] = 0.0; continue; }
                    double pf = Sigmoid(_o[j]);
                    double pred = pf * 100.0;
                    double tgt = ClampPct(a);
                    double e = pred - tgt;
                    loss += e * e;
                    _do[j] = 2.0 * e * invK * 100.0 * pf * (1.0 - pf);
                }
                loss = kAvail > 0 ? loss / kAvail : 0.0;

                // ---- Head backward: dh = Wh^T do; accumulate gWh, gbh. ----
                for (int a = 0; a < H; a++)
                {
                    double hv = _h[a];
                    double acc = 0.0;
                    for (int j = 0; j < 4; j++)
                    {
                        _gWh[a * 4 + j] += _do[j] * hv;
                        acc += _do[j] * _Wh[a * 4 + j];
                    }
                    _dh[a] = acc;
                }
                for (int j = 0; j < 4; j++) _gbh[j] += _do[j];

                // ---- GRU backward through time.
                // Per step t, with stored z, r, n (post-tanh), hprev:
                //   dz    = dh .* (hprev - n)
                //   dn    = dh .* (1 - z)
                //   dnpre = dn .* (1 - n^2)
                //   du    = Un^T . dnpre            (u = r .* hprev)
                //   drpre = (du .* hprev) .* r .* (1-r)
                //   dhprev = dh .* z + du .* r
                for (int t = L - 1; t >= 0; t--)
                {
                    // x for this step into _row scratch (normalized, stored).
                    for (int i = 0; i < D; i++) _row[i] = _bX[t, i];

                    for (int a = 0; a < H; a++)
                    {
                        double z = _bZ[t, a], n = _bN[t, a], hpv = _bHp[t, a];
                        _dz[a] = _dh[a] * (hpv - n);
                        double dn = _dh[a] * (1.0 - z);
                        _dnpre[a] = dn * (1.0 - n * n);
                    }
                    // du[b] = sum_a dnpre[a] * Un[b*H + a]
                    for (int b = 0; b < H; b++)
                    {
                        double s = 0.0;
                        for (int a = 0; a < H; a++) s += _dnpre[a] * _Un[b * H + a];
                        _du[b] = s;
                    }
                    for (int a = 0; a < H; a++)
                    {
                        double r = _bR[t, a], hpv = _bHp[t, a];
                        double dr = _du[a] * hpv;          // d/d r[a]
                        _drpre[a] = dr * r * (1.0 - r);    // through sigmoid

                        // z gate
                        _gbz[a] += _dz[a];
                        for (int i = 0; i < D; i++) _gWz[i * H + a] += _dz[a] * _row[i];
                        for (int b = 0; b < H; b++) _gUz[b * H + a] += _dz[a] * _bHp[t, b];

                        // r gate
                        _gbr[a] += _drpre[a];
                        for (int i = 0; i < D; i++) _gWr[i * H + a] += _drpre[a] * _row[i];
                        for (int b = 0; b < H; b++) _gUr[b * H + a] += _drpre[a] * _bHp[t, b];

                        // candidate n gate
                        _gbn[a] += _dnpre[a];
                        for (int i = 0; i < D; i++) _gWn[i * H + a] += _dnpre[a] * _row[i];
                        for (int b = 0; b < H; b++) _gUn[b * H + a] += _dnpre[a] * (_bR[t, b] * _bHp[t, b]);
                    }
                    // propagate dh to the previous timestep
                    for (int a = 0; a < H; a++)
                        _dh[a] = _dh[a] * _bZ[t, a] + _du[a] * _bR[t, a];
                }

                _lastLoss = loss;
                _learnSteps++;
                _isTrained = true;

                // ---- SGD update with per-element clip. ----
                SgdStep(_Wz, _gWz); SgdStep(_Uz, _gUz); SgdStep(_bz, _gbz);
                SgdStep(_Wr, _gWr); SgdStep(_Ur, _gUr); SgdStep(_br, _gbr);
                SgdStep(_Wn, _gWn); SgdStep(_Un, _gUn); SgdStep(_bn, _gbn);
                SgdStep(_Wh, _gWh); SgdStep(_bh, _gbh);
            }
        }

        private void SgdStep(double[] w, double[] g)
        {
            for (int i = 0; i < w.Length; i++)
            {
                double gv = g[i];
                if (double.IsNaN(gv) || double.IsInfinity(gv)) gv = 0.0;
                if (gv > GRAD_CLIP) gv = GRAD_CLIP;
                if (gv < -GRAD_CLIP) gv = -GRAD_CLIP;
                w[i] -= LEARN_RATE * gv;
                if (double.IsNaN(w[i]) || double.IsInfinity(w[i])) w[i] = 0.0;
            }
        }

        // =====================================================================
        // PREDICTOR-V1: synthetic warm-start training
        // =====================================================================

        /// <summary>
        /// PREDICTOR-V1: deterministic warm-start on synthetic trajectories so
        /// predictions work from minute one on a fresh install. Scenario
        /// families (cycled by index): RAM linear ramps (40->90%-ish over the
        /// window), sudden process-kill drops, CPU spikes/plateaus, thermal
        /// rises, idle plateaus. Each scenario is a full window + known future.
        /// </summary>
        public void SeedSyntheticTraining(int scenarios, int epochs = SEED_EPOCHS)
        {
            lock (_lock)
            {
                if (scenarios <= 0) scenarios = 1;
                if (epochs <= 0) epochs = 1;

                int L = _seqLen, D = _inputDim;
                double[,] win = new double[L, D];
                double[] fut = new double[4];
                int[] order = new int[scenarios];
                for (int i = 0; i < scenarios; i++) order[i] = i;

                for (int ep = 0; ep < epochs; ep++)
                {
                    // Deterministic Fisher-Yates shuffle.
                    for (int i = scenarios - 1; i > 0; i--)
                    {
                        int j = _rnd.Next(i + 1);
                        int tmp = order[i]; order[i] = order[j]; order[j] = tmp;
                    }
                    for (int s = 0; s < scenarios; s++)
                    {
                        GenerateScenario(order[s], win, fut, L, D);
                        // Lock is re-entrant on this thread, so the public
                        // ObserveAndLearn can be reused safely here.
                        ObserveAndLearn(win, fut);
                    }
                }
                _isTrained = true;
            }
        }

        // PREDICTOR-V1: scenario generator (deterministic given _rnd state).
        // Feature layout mirrors ProcessFeatureCollector's base ordering as
        // closely as possible: [0]=CPU%, [1]=RAM%, [2]=GPU%, [3]=Disk%,
        // [4]=CpuTemp, [5]=GpuTemp; remaining enriched features stay 0.
        private void GenerateScenario(int idx, double[,] win, double[] fut, int L, int D)
        {
            int family = idx % 5;
            for (int t = 0; t < L; t++)
                for (int i = 0; i < D; i++)
                    win[t, i] = 0.0;

            double ramStart, ramEnd, cpuStart, cpuEnd, tempStart, tempEnd;
            double dropAmt = 0.0, spikeCpu = 0.0;
            int dropAt = L / 2;
            int spikeAt = L / 3;

            switch (family)
            {
                case 0: // RAM linear ramp (~40 -> ~90)
                    ramStart = 35.0 + _rnd.NextDouble() * 20.0;
                    ramEnd = Math.Min(97.0, ramStart + 40.0 + _rnd.NextDouble() * 10.0);
                    cpuStart = 25.0; cpuEnd = 45.0;
                    tempStart = 48.0; tempEnd = 62.0;
                    break;
                case 1: // sudden process-kill drop
                    ramStart = 80.0 + _rnd.NextDouble() * 10.0;
                    ramEnd = ramStart;
                    dropAmt = 20.0 + _rnd.NextDouble() * 10.0;
                    cpuStart = 30.0; cpuEnd = 30.0;
                    tempStart = 55.0; tempEnd = 55.0;
                    break;
                case 2: // CPU spike / plateau
                    ramStart = 50.0; ramEnd = 60.0;
                    cpuStart = 35.0; cpuEnd = 40.0;
                    spikeCpu = 85.0 + _rnd.NextDouble() * 10.0;
                    tempStart = 50.0; tempEnd = 55.0;
                    break;
                case 3: // thermal rise
                    ramStart = 45.0; ramEnd = 55.0;
                    cpuStart = 40.0; cpuEnd = 60.0;
                    tempStart = 55.0; tempEnd = 85.0;
                    break;
                default: // idle plateau (family 4)
                    ramStart = 25.0 + _rnd.NextDouble() * 15.0; ramEnd = ramStart;
                    cpuStart = 5.0 + _rnd.NextDouble() * 10.0; cpuEnd = cpuStart;
                    tempStart = 38.0 + _rnd.NextDouble() * 10.0; tempEnd = tempStart;
                    break;
            }

            double cpuLast = 0.0, tempLast = 0.0, ramLast = 0.0;
            for (int t = 0; t < L; t++)
            {
                double p = L > 1 ? (double)t / (double)(L - 1) : 1.0;
                double ram = ramStart + (ramEnd - ramStart) * p + (_rnd.NextDouble() * 2 - 1) * 0.6;
                double cpu = cpuStart + (cpuEnd - cpuStart) * p + (_rnd.NextDouble() * 2 - 1) * 2.0;
                double temp = tempStart + (tempEnd - tempStart) * p + (_rnd.NextDouble() * 2 - 1) * 1.0;

                if (family == 1 && t >= dropAt) ram -= dropAmt;
                if (family == 2 && t >= spikeAt)
                {
                    cpu = spikeCpu + (_rnd.NextDouble() * 2 - 1) * 2.0;
                    temp += 20.0;
                }

                ram = ClampPct(ram); cpu = ClampPct(cpu); temp = ClampPct(temp);
                win[t, 0] = cpu;
                win[t, 1] = ram;
                win[t, 2] = ClampPct(cpu * 0.3 + _rnd.NextDouble() * 5.0);
                win[t, 3] = ClampPct(20.0 + 10.0 * p);
                win[t, 4] = temp;
                win[t, 5] = ClampPct(temp * 0.8);
                for (int i = 6; i < D; i++) win[t, i] = 0.0;

                cpuLast = cpu; tempLast = temp; ramLast = ram;
            }

            // PREDICTOR-V1: known futures (trend continuation).
            double span = ramEnd - ramStart;
            switch (family)
            {
                case 0:
                    fut[0] = ClampPct(ramEnd + span * 0.15);
                    fut[1] = ClampPct(ramEnd + span * 0.35);
                    fut[2] = ClampPct(cpuEnd + 5.0);
                    fut[3] = ClampPct(tempEnd + 3.0);
                    break;
                case 1:
                    fut[0] = ClampPct(ramLast + 2.0);
                    fut[1] = ClampPct(ramLast + 1.0);
                    fut[2] = ClampPct(cpuLast);
                    fut[3] = ClampPct(tempLast - 2.0);
                    break;
                case 2:
                    fut[0] = ClampPct(ramLast + 2.0);
                    fut[1] = ClampPct(ramLast + 4.0);
                    fut[2] = ClampPct(cpuLast);
                    fut[3] = ClampPct(tempLast + 2.0);
                    break;
                case 3:
                    fut[0] = ClampPct(ramLast + 1.0);
                    fut[1] = ClampPct(ramLast + 2.0);
                    fut[2] = ClampPct(cpuLast + 3.0);
                    fut[3] = ClampPct(tempLast + 3.0);
                    break;
                default:
                    fut[0] = ClampPct(ramLast);
                    fut[1] = ClampPct(ramLast);
                    fut[2] = ClampPct(cpuLast);
                    fut[3] = ClampPct(tempLast);
                    break;
            }
        }

        // =====================================================================
        // PREDICTOR-V1: persistence (versioned text + SHA256 sidecar, fail closed)
        // =====================================================================

        /// <summary>
        /// PREDICTOR-V1: save weights + normalizer state + training flags to a
        /// versioned text file with a SHA256 .sha sidecar. Temp+replace write.
        /// Returns false (never throws) on IO failure.
        /// </summary>
        public bool Save(string path)
        {
            try
            {
                lock (_lock)
                {
                    if (string.IsNullOrEmpty(path)) return false;
                    var sb = new StringBuilder(64 * 1024);
                    sb.Append(FILE_TAG).Append('|')
                      .Append(_inputDim.ToString(CultureInfo.InvariantCulture)).Append('|')
                      .Append(_hiddenDim.ToString(CultureInfo.InvariantCulture)).Append('|')
                      .Append(_seqLen.ToString(CultureInfo.InvariantCulture)).Append('|')
                      .Append(ParamCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
                    sb.Append("T|").Append(_isTrained ? "1" : "0").Append('|')
                      .Append(_learnSteps.ToString(CultureInfo.InvariantCulture)).Append('|')
                      .Append(_lastLoss.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
                    sb.Append("N|");
                    for (int i = 0; i < _nm.Length; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append(_nm[i].ToString("R", CultureInfo.InvariantCulture));
                    }
                    sb.Append('|');
                    for (int i = 0; i < _ns.Length; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append(_ns[i].ToString("R", CultureInfo.InvariantCulture));
                    }
                    sb.Append('|');
                    for (int i = 0; i < _nc.Length; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append(_nc[i].ToString(CultureInfo.InvariantCulture));
                    }
                    sb.Append('\n');
                    AppendArray(sb, _Wz); AppendArray(sb, _Uz); AppendArray(sb, _bz);
                    AppendArray(sb, _Wr); AppendArray(sb, _Ur); AppendArray(sb, _br);
                    AppendArray(sb, _Wn); AppendArray(sb, _Un); AppendArray(sb, _bn);
                    AppendArray(sb, _Wh); AppendArray(sb, _bh);

                    string dir = Path.GetDirectoryName(Path.GetFullPath(path));
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    string tmp = path + ".tmp." + Guid.NewGuid().ToString("N");
                    File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                    try
                    {
                        if (File.Exists(path)) File.Replace(tmp, path, null);
                        else File.Move(tmp, path);
                    }
                    catch
                    {
                        try { if (File.Exists(path)) File.Delete(path); File.Move(tmp, path); }
                        catch { SafeDelete(tmp); return false; }
                    }
                    WriteShaSidecar(path);
                    return true;
                }
            }
            catch (Exception ex)
            {
                LogSafe("TimeSeriesPredictor.Save", ex.Message);
                return false;
            }
        }

        private static void AppendArray(StringBuilder sb, double[] arr)
        {
            for (int i = 0; i < arr.Length; i++)
                sb.Append("W|").Append(arr[i].ToString("R", CultureInfo.InvariantCulture)).Append('\n');
        }

        private static void WriteShaSidecar(string path)
        {
            try
            {
                using (var fs = File.OpenRead(path))
                using (var sha = new System.Security.Cryptography.SHA256Managed())
                {
                    byte[] hash = sha.ComputeHash(fs);
                    var sb = new StringBuilder(hash.Length * 2);
                    for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("X2"));
                    File.WriteAllText(path + ".sha", sb.ToString());
                }
            }
            catch (Exception ex) { LogSafe("TimeSeriesPredictor.Save.Sha", ex.Message); }
        }

        private static bool VerifyShaSidecar(string path)
        {
            // FAIL CLOSED: a missing sidecar is as untrustworthy as a mismatch.
            string shaPath = path + ".sha";
            if (!File.Exists(shaPath)) return false;
            string expected = File.ReadAllText(shaPath).Trim();
            using (var fs = File.OpenRead(path))
            using (var sha = new System.Security.Cryptography.SHA256Managed())
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("X2"));
                return string.Equals(sb.ToString(), expected, StringComparison.Ordinal);
            }
        }

        /// <summary>
        /// PREDICTOR-V1: load a checkpoint saved by Save(). FAIL CLOSED on
        /// checksum mismatch, missing sidecar, dimension mismatch or any parse
        /// error: the instance keeps its current (default) state and the method
        /// returns false. Never throws.
        /// </summary>
        public bool Load(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
                if (!VerifyShaSidecar(path))
                {
                    LogSafe("TimeSeriesPredictor.Load",
                        "Checksum sidecar missing/mismatch for '" + path + "' - load refused (fail closed).");
                    return false;
                }

                string[] lines = File.ReadAllLines(path);
                if (lines.Length < 3) return false;

                // Header: #V1|inputDim|hiddenDim|seqLen|paramCount
                string[] head = lines[0].Split('|');
                if (head.Length != 5 || head[0] != FILE_TAG) return false;
                int d, h, l, pc;
                if (!int.TryParse(head[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out d) ||
                    !int.TryParse(head[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out h) ||
                    !int.TryParse(head[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out l) ||
                    !int.TryParse(head[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out pc)) return false;
                if (d != _inputDim || h != _hiddenDim || l != _seqLen || pc != ParamCount)
                {
                    LogSafe("TimeSeriesPredictor.Load",
                        "Dimension mismatch (" + head[1] + "/" + head[2] + "/" + head[3] + ") vs (" +
                        _inputDim + "/" + _hiddenDim + "/" + _seqLen + ") - load refused.");
                    return false;
                }

                // T line: trained | steps | lastLoss
                string[] tParts = lines[1].Split('|');
                if (tParts.Length != 4 || tParts[0] != "T") return false;
                if (tParts[1] != "0" && tParts[1] != "1") return false;
                bool trained = tParts[1] == "1";
                long steps;
                double lastLoss;
                if (!long.TryParse(tParts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out steps)) return false;
                if (!double.TryParse(tParts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out lastLoss)) return false;

                // N line: mean|std|count
                string[] nLine = lines[2].Split('|');
                if (nLine.Length != 4 || nLine[0] != "N") return false;
                string[] mStr = nLine[1].Split(',');
                string[] sStr = nLine[2].Split(',');
                string[] cStr = nLine[3].Split(',');
                if (mStr.Length != _inputDim || sStr.Length != _inputDim || cStr.Length != _inputDim) return false;
                double[] tm = new double[_inputDim], ts = new double[_inputDim];
                int[] tc = new int[_inputDim];
                for (int i = 0; i < _inputDim; i++)
                {
                    if (!double.TryParse(mStr[i], NumberStyles.Float, CultureInfo.InvariantCulture, out tm[i])) return false;
                    if (!double.TryParse(sStr[i], NumberStyles.Float, CultureInfo.InvariantCulture, out ts[i])) return false;
                    if (!int.TryParse(cStr[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out tc[i])) return false;
                    if (double.IsNaN(tm[i]) || double.IsInfinity(tm[i]) ||
                        double.IsNaN(ts[i]) || double.IsInfinity(ts[i]) || ts[i] < 0) return false;
                }

                // Weights: exactly ParamCount "W|" lines, parsed into temporaries
                // so a partial file can never corrupt live state.
                int expectedLines = 3 + pc;
                if (lines.Length < expectedLines) return false;
                double[] tWz = new double[d * h], tUz = new double[h * h], tbz = new double[h];
                double[] tWr = new double[d * h], tUr = new double[h * h], tbr = new double[h];
                double[] tWn = new double[d * h], tUn = new double[h * h], tbn = new double[h];
                double[] tWh = new double[h * 4], tbh = new double[4];
                int idx = 3;
                if (!ReadArray(lines, ref idx, tWz)) return false;
                if (!ReadArray(lines, ref idx, tUz)) return false;
                if (!ReadArray(lines, ref idx, tbz)) return false;
                if (!ReadArray(lines, ref idx, tWr)) return false;
                if (!ReadArray(lines, ref idx, tUr)) return false;
                if (!ReadArray(lines, ref idx, tbr)) return false;
                if (!ReadArray(lines, ref idx, tWn)) return false;
                if (!ReadArray(lines, ref idx, tUn)) return false;
                if (!ReadArray(lines, ref idx, tbn)) return false;
                if (!ReadArray(lines, ref idx, tWh)) return false;
                if (!ReadArray(lines, ref idx, tbh)) return false;

                // Commit only after a full successful parse.
                lock (_lock)
                {
                    Array.Copy(tWz, _Wz, tWz.Length); Array.Copy(tUz, _Uz, tUz.Length); Array.Copy(tbz, _bz, tbz.Length);
                    Array.Copy(tWr, _Wr, tWr.Length); Array.Copy(tUr, _Ur, tUr.Length); Array.Copy(tbr, _br, tbr.Length);
                    Array.Copy(tWn, _Wn, tWn.Length); Array.Copy(tUn, _Un, tUn.Length); Array.Copy(tbn, _bn, tbn.Length);
                    Array.Copy(tWh, _Wh, tWh.Length); Array.Copy(tbh, _bh, tbh.Length);
                    Array.Copy(tm, _nm, tm.Length); Array.Copy(ts, _ns, ts.Length); Array.Copy(tc, _nc, tc.Length);
                    _isTrained = trained;
                    _learnSteps = steps;
                    _lastLoss = lastLoss;
                }
                return true;
            }
            catch (Exception ex)
            {
                LogSafe("TimeSeriesPredictor.Load", ex.Message);
                return false;
            }
        }

        private static bool ReadArray(string[] lines, ref int idx, double[] dest)
        {
            for (int i = 0; i < dest.Length; i++)
            {
                if (idx >= lines.Length) return false;
                string line = lines[idx++];
                if (line.Length < 2 || line[0] != 'W' || line[1] != '|') return false;
                double v;
                if (!double.TryParse(line.Substring(2), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return false;
                if (double.IsNaN(v) || double.IsInfinity(v)) return false;
                dest[i] = v;
            }
            return true;
        }

        private static void SafeDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static void LogSafe(string tag, string msg)
        {
            try { CWLog.Warn(tag, msg); } catch { }
        }
    }
}
