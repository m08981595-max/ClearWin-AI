using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace ClearWin
{
    // =====================================================================
    // ShadowEvaluator — records what a policy WOULD have done.
    //
    // WHAT SHADOW MODE IS
    // The engine keeps executing its fixed rules. Alongside each executed
    // action, this evaluator records:
    //   - the real feature vector at decision time
    //   - the action the rules actually took
    //   - the action a policy would have taken, if a policy is loaded
    //   - whether the two agree
    //
    // Nothing here executes anything. That is the point: shadow mode collects
    // the (state, action) pairs and the OutcomeProbe collects the measured
    // reward for the action that DID run, and together they form the dataset
    // a policy can be trained on — without changing behaviour by one byte.
    //
    // WHEN NO POLICY IS LOADED
    // The record is still written, with policy_action = null. That is the
    // honest starting state: the feature/action pairs are exactly what the
    // first training run needs, and pretending a policy exists before one
    // has been trained would be the same mistake the earlier "oracle" made.
    //
    // The policy file must declare feature_order and feature_scale. A file
    // whose declared order or scale differs from DecisionFeatures is refused,
    // and the evaluator degrades to recording features only.
    // =====================================================================
    public static class ShadowEvaluator
    {
        private const long MAX_FILE_BYTES = 5L * 1024 * 1024;

        private static readonly object _lock = new object();
        private static bool _loaded;
        private static bool _hasPolicy;
        private static string _policyVersion = "";
        private static string _policyPath = "";
        private static string[] _policyActions;
        private static double[][] _policyWeights;
        private static double[] _policyBias;
        private static string _rejectReason = "";
        private static long _records;
        private static long _agreements;

        public static bool HasPolicy { get { lock (_lock) return _hasPolicy; } }
        public static string PolicyVersion { get { lock (_lock) return _policyVersion; } }
        public static string RejectReason { get { lock (_lock) return _rejectReason; } }
        public static long Records { get { lock (_lock) return _records; } }
        public static long Agreements { get { lock (_lock) return _agreements; } }

        private static string FilePath()
        {
            string dir = TestSandbox.DataRoot("shadow",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClearWin", "shadow"));
            try { if (!Directory.Exists(dir)) Directory.CreateDirectory(dir); } catch { }
            return Path.Combine(dir, "shadow.jsonl");
        }

        private static string PolicyFilePath()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string p1 = Path.Combine(baseDir, "Resources", "AI", "policy_shadow.json");
            if (File.Exists(p1)) return p1;
            string p2 = Path.Combine(baseDir, "..", "..", "Resources", "AI", "policy_shadow.json");
            try { if (File.Exists(p2)) return Path.GetFullPath(p2); } catch { }
            return p1;
        }

        /// <summary>
        /// Loads the shadow policy if one is present. Absence is not an error:
        /// the evaluator then records features and actual actions only.
        /// </summary>
        public static void EnsureLoaded()
        {
            lock (_lock)
            {
                if (_loaded) return;
                _loaded = true;
                try
                {
                    string path = PolicyFilePath();
                    if (!File.Exists(path))
                    {
                        _hasPolicy = false;
                        _rejectReason = "no policy file at " + path;
                        return;
                    }
                    LoadFrom(path);
                }
                catch (Exception ex)
                {
                    _hasPolicy = false;
                    _rejectReason = "load failed: " + ex.Message;
                    CWLog.Error("ShadowEvaluator.Load", ex);
                }
            }
        }

        private static void LoadFrom(string path)
        {
            string json = File.ReadAllText(path, Encoding.UTF8);

            string declaredOrder = ExtractString(json, "feature_order");
            string declaredScale = ExtractString(json, "feature_scale");

            // The mapping check. A file that declares another feature space must
            // never be scored against this one.
            string[] names = SplitNames(declaredOrder);
            if (names.Length != DecisionFeatures.COUNT)
            {
                _hasPolicy = false;
                _rejectReason = "feature_order length " + names.Length + " != " + DecisionFeatures.COUNT;
                return;
            }
            for (int i = 0; i < names.Length; i++)
            {
                if (!string.Equals(names[i], DecisionFeatures.Order[i], StringComparison.OrdinalIgnoreCase))
                {
                    _hasPolicy = false;
                    _rejectReason = "feature_order[" + i + "]='" + names[i] + "' expected '" + DecisionFeatures.Order[i] + "'";
                    return;
                }
            }
            if (!string.Equals(declaredScale, DecisionFeatures.Scale, StringComparison.OrdinalIgnoreCase))
            {
                _hasPolicy = false;
                _rejectReason = "feature_scale '" + declaredScale + "' expected '" + DecisionFeatures.Scale + "'";
                return;
            }

            _policyActions = SplitNames(ExtractString(json, "actions"));
            _policyWeights = ParseMatrix(ExtractArray(json, "weights"));
            _policyBias = ParseVector(ExtractArray(json, "biases"));

            if (_policyActions.Length == 0 || _policyWeights == null || _policyBias == null)
            {
                _hasPolicy = false;
                _rejectReason = "weights/biases/actions missing or malformed";
                return;
            }
            if (_policyWeights.Length != _policyActions.Length || _policyBias.Length != _policyActions.Length)
            {
                _hasPolicy = false;
                _rejectReason = "weights rows " + _policyWeights.Length + " != actions " + _policyActions.Length;
                return;
            }
            for (int a = 0; a < _policyWeights.Length; a++)
            {
                if (_policyWeights[a] == null || _policyWeights[a].Length != DecisionFeatures.COUNT)
                {
                    _hasPolicy = false;
                    _rejectReason = "weights row " + a + " is not " + DecisionFeatures.COUNT + " wide";
                    return;
                }
            }

            _policyVersion = ExtractString(json, "version");
            _policyPath = path;
            _hasPolicy = true;
            _rejectReason = "";
        }

        /// <summary>
        /// Scores the loaded policy on a feature vector and returns the action
        /// name it would take, or null when no policy is usable.
        /// </summary>
        public static string Predict(DecisionFeatures f, out double[] scores)
        {
            scores = null;
            if (f == null) return null;
            lock (_lock)
            {
                if (!_hasPolicy || _policyWeights == null) return null;

                // An unmeasured feature contributes 0 rather than being treated
                // as a strong signal either way. The record still carries null
                // so the trainer can see what was missing.
                scores = new double[_policyWeights.Length];
                int best = 0;
                for (int a = 0; a < _policyWeights.Length; a++)
                {
                    double s = _policyBias[a];
                    for (int i = 0; i < DecisionFeatures.COUNT; i++)
                    {
                        if (!f.Has[i]) continue;
                        s += _policyWeights[a][i] * f.V[i];
                    }
                    scores[a] = s;
                    if (s > scores[best]) best = a;
                }
                return _policyActions[best];
            }
        }

        /// <summary>
        /// Records one shadow comparison. Never throws, never executes.
        /// </summary>
        public static void Observe(string decisionId, string actualAction, DecisionFeatures f)
        {
            if (f == null) return;
            try
            {
                EnsureLoaded();

                double[] scores;
                string policyAction = Predict(f, out scores);
                bool agree = policyAction != null &&
                             string.Equals(policyAction, actualAction, StringComparison.OrdinalIgnoreCase);

                var sb = new StringBuilder(512);
                sb.Append("{");
                sb.Append("\"ts\":\"").Append(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)).Append("\",");
                sb.Append("\"decision_id\":\"").Append(Esc(decisionId)).Append("\",");
                sb.Append("\"actual_action\":\"").Append(Esc(actualAction)).Append("\",");
                sb.Append("\"policy_action\":").Append(policyAction == null ? "null" : "\"" + Esc(policyAction) + "\"").Append(",");
                sb.Append("\"agree\":").Append(agree ? "true" : "false").Append(",");
                sb.Append("\"policy_version\":").Append(policyAction == null ? "null" : "\"" + Esc(_policyVersion) + "\"").Append(",");
                sb.Append("\"feature_order\":\"").Append(string.Join(",", DecisionFeatures.Order)).Append("\",");
                sb.Append("\"feature_scale\":\"").Append(DecisionFeatures.Scale).Append("\",");
                sb.Append("\"measured\":").Append(f.MeasuredCount()).Append(",");
                sb.Append("\"features\":").Append(f.ToJsonArray()).Append(",");
                sb.Append("\"policy_scores\":").Append(ScoresJson(scores));
                sb.Append("}");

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
                    catch { }

                    File.AppendAllText(path, sb.ToString() + Environment.NewLine, Encoding.UTF8);
                    _records++;
                    if (agree) _agreements++;
                }
            }
            catch (Exception ex)
            {
                CWLog.Error("ShadowEvaluator.Observe", ex);
            }
        }

        private static string ScoresJson(double[] scores)
        {
            if (scores == null) return "null";
            var sb = new StringBuilder(128);
            sb.Append("[");
            for (int i = 0; i < scores.Length; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append(scores[i].ToString("F4", CultureInfo.InvariantCulture));
            }
            sb.Append("]");
            return sb.ToString();
        }

        private static string Esc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
        }

        // ---------------- tiny JSON readers (no external dependency) --------

        private static string ExtractString(string json, string key)
        {
            int k = json.IndexOf("\"" + key + "\"", StringComparison.OrdinalIgnoreCase);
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

        private static string ExtractArray(string json, string key)
        {
            int k = json.IndexOf("\"" + key + "\"", StringComparison.OrdinalIgnoreCase);
            if (k < 0) return "";
            int colon = json.IndexOf(':', k);
            if (colon < 0) return "";
            int open = json.IndexOf('[', colon);
            if (open < 0) return "";
            int depth = 0;
            for (int i = open; i < json.Length; i++)
            {
                if (json[i] == '[') depth++;
                else if (json[i] == ']')
                {
                    depth--;
                    if (depth == 0) return json.Substring(open, i - open + 1);
                }
            }
            return "";
        }

        private static string[] SplitNames(string csv)
        {
            if (string.IsNullOrEmpty(csv)) return new string[0];
            string[] parts = csv.Split(',');
            var list = new List<string>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                string t = parts[i].Trim();
                if (t.Length > 0) list.Add(t);
            }
            return list.ToArray();
        }

        private static double[][] ParseMatrix(string arr)
        {
            if (string.IsNullOrEmpty(arr)) return null;
            var rows = new List<double[]>();
            int i = 0;
            while (i < arr.Length)
            {
                int open = arr.IndexOf('[', i);
                if (open < 0) break;
                // Skip the outer bracket: only inner brackets are rows.
                if (open == 0) { i = 1; continue; }
                int close = arr.IndexOf(']', open);
                if (close < 0) break;
                string inner = arr.Substring(open + 1, close - open - 1);
                var v = ParseVector("[" + inner + "]");
                if (v == null) return null;
                rows.Add(v);
                i = close + 1;
            }
            return rows.Count == 0 ? null : rows.ToArray();
        }

        private static double[] ParseVector(string arr)
        {
            if (string.IsNullOrEmpty(arr)) return null;
            string body = arr.Trim();
            if (body.StartsWith("[")) body = body.Substring(1);
            if (body.EndsWith("]")) body = body.Substring(0, body.Length - 1);
            string[] parts = body.Split(',');
            var list = new List<double>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                string t = parts[i].Trim();
                if (t.Length == 0) continue;
                double d;
                if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return null;
                if (double.IsNaN(d) || double.IsInfinity(d)) return null;
                list.Add(d);
            }
            return list.ToArray();
        }

        /// <summary>Clears loaded state so tests can reload a different file.</summary>
        public static void Reset()
        {
            lock (_lock)
            {
                _loaded = false;
                _hasPolicy = false;
                _policyVersion = "";
                _policyPath = "";
                _policyActions = null;
                _policyWeights = null;
                _policyBias = null;
                _rejectReason = "";
                _records = 0;
                _agreements = 0;
            }
        }
    }
}
