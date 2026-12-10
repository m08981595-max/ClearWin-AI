using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace ClearWin
{
    internal static class LocalWebBridge
    {
        private static HttpListener _listener;
        private static Thread _thread;
        private static volatile bool _running;
        private static MainWindow _mainWindow;
        public const int DEFAULT_PORT = 27219;
        public static int Port = DEFAULT_PORT;
        public const int PORT = 27219;
        private static string _sessionToken;
        private static DateTime _sessionTokenIssuedUtc = DateTime.UtcNow;

        // SECURITY-FIX F-02: the bearer token is rotated periodically. It is no longer injected
        // into served HTML at all, so rotation cannot break the dashboard; it only limits the
        // lifetime of any token a local process might still observe elsewhere.
        private static readonly TimeSpan TokenRotationInterval = TimeSpan.FromMinutes(30);

        // SECURITY-FIX F-15: basic abuse throttle for POST /api/action. Unlimited token guessing
        // from a local process is no longer free: after 30 failures within 60 seconds the endpoint
        // enters a 60-second cooldown (429).
        private static readonly object AuthThrottleLock = new object();
        private static int _authFailCount;
        private static DateTime _authFailWindowStartUtc = DateTime.UtcNow;
        private static DateTime _authCooldownUntilUtc = DateTime.MinValue;
        private const int AUTH_FAIL_LIMIT = 30;

        public static string SessionToken
        {
            get { return _sessionToken; }
            internal set { _sessionToken = value; }
        }

        // SECURITY-FIX (regression hardening): diagnostics for the most recent Start() bind
        // failure. Previously a bind exception was swallowed by a single log line and the
        // bridge stayed permanently dead for the whole process lifetime with no way to tell.
        internal static string LastStartError { get; private set; }

        public static void Start(MainWindow owner)
        {
            _mainWindow = owner;
            if (_running) return;
            LastStartError = null;

            // SECURITY-FIX (regression hardening): bounded retry on bind. A transient port
            // conflict (previous instance still releasing the socket, or a concurrent process
            // holding the test port) used to kill the bridge silently — every later probe then
            // observed a connection failure instead of an HTTP response.
            for (int attempt = 1; attempt <= 3 && !_running; attempt++)
            {
                try
                {
                    _sessionToken = GenerateSessionToken();
                    _sessionTokenIssuedUtc = DateTime.UtcNow;

                    _listener = new HttpListener();
                    _listener.Prefixes.Add("http://127.0.0.1:" + Port + "/");
                    _listener.Prefixes.Add("http://localhost:" + Port + "/");
                    _listener.Start();
                    _running = true;
                    _thread = new Thread(ListenLoop) { IsBackground = true, Name = "CW_WebBridge" };
                    _thread.Start();
                    CWLog.Info("WebBridge", "LocalWebBridge listening on port " + Port);
                }
                catch (Exception ex)
                {
                    LastStartError = ex.Message;
                    if (_listener != null)
                    {
                        try { _listener.Close(); } catch { }
                        _listener = null;
                    }
                    if (attempt < 3) Thread.Sleep(400);
                }
            }

            if (!_running)
            {
                CWLog.Warn("WebBridge", "Could not bind local HTTP listener after 3 attempts: " + (LastStartError ?? "unknown"));
            }
        }

        public static void Stop()
        {
            _running = false;
            try
            {
                if (_listener != null && _listener.IsListening)
                {
                    _listener.Stop();
                    _listener.Close();
                }
            }
            catch { }
            _listener = null;
            _sessionToken = null;
        }

        private static void ListenLoop()
        {
            while (_running && _listener != null && _listener.IsListening)
            {
                try
                {
                    var ctx = _listener.GetContext();
                    ThreadPool.QueueUserWorkItem(_ => HandleRequest(ctx));
                }
                catch
                {
                    if (!_running) break;
                }
            }
        }

        internal static bool IsTrustedOrigin(string origin, bool allowEmpty = false)
        {
            if (string.IsNullOrEmpty(origin)) return allowEmpty;
            if (origin.Equals("null", StringComparison.OrdinalIgnoreCase)) return false;
            string p1 = "http://127.0.0.1:" + Port;
            string p2 = "http://localhost:" + Port;
            return origin.Equals(p1, StringComparison.OrdinalIgnoreCase) ||
                   origin.StartsWith(p1 + "/", StringComparison.OrdinalIgnoreCase) ||
                   origin.Equals(p2, StringComparison.OrdinalIgnoreCase) ||
                   origin.StartsWith(p2 + "/", StringComparison.OrdinalIgnoreCase) ||
                   origin.Equals("https://appassets.html", StringComparison.OrdinalIgnoreCase) ||
                   origin.StartsWith("https://appassets.html/", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsTrustedReferer(string referer, bool allowEmpty = false)
        {
            if (string.IsNullOrEmpty(referer)) return allowEmpty;
            string p1 = "http://127.0.0.1:" + Port;
            string p2 = "http://localhost:" + Port;
            return referer.Equals(p1, StringComparison.OrdinalIgnoreCase) ||
                   referer.StartsWith(p1 + "/", StringComparison.OrdinalIgnoreCase) ||
                   referer.Equals(p2, StringComparison.OrdinalIgnoreCase) ||
                   referer.StartsWith(p2 + "/", StringComparison.OrdinalIgnoreCase) ||
                   referer.Equals("https://appassets.html", StringComparison.OrdinalIgnoreCase) ||
                   referer.StartsWith("https://appassets.html/", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsSensitiveBridgeAction(string action)
        {
            if (string.IsNullOrEmpty(action)) return true;
            string a = action.ToLowerInvariant().Trim();
            return a.Contains("disable-defender") ||
                   a.Contains("debloat") ||
                   a.Contains("disable-core-isolation") ||
                   a.Contains("remove-onedrive") ||
                   a.Contains("remove-gaming") ||
                   a.Contains("set-services") ||
                   a.Contains("clean") ||
                   a.Contains("kill-process") ||
                   a.Contains("restore-point") ||
                   a.Contains("create-restore") ||
                   a.Contains("flush-dns") ||
                   a.Contains("risky-network") ||
                   a == "services" ||
                   a == "reset" ||
                   a == "optimize-all" ||
                   a == "boost" ||
                   a.StartsWith("tweak:") ||
                   a.StartsWith("undo:") ||
                   a.StartsWith("clean:") ||
                   a.StartsWith("tool:") ||
                   a.StartsWith("admin:") ||
                   a.StartsWith("autonomy:") ||
                   a.StartsWith("startup.") ||
                   a.StartsWith("recovery.") ||
                   a.StartsWith("settings:") ||
                   a.StartsWith("settings.") ||
                   a == "ai:kill-toggle" ||
                   a == "ai.toggle" ||
                   a == "ai:toggle" ||
                   a == "ai.deep-train";
        }

        private static void SendJsonResponse(HttpListenerResponse res, int statusCode, string json)
        {
            res.StatusCode = statusCode;
            res.ContentType = "application/json; charset=utf-8";
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            res.ContentLength64 = bytes.Length;
            res.OutputStream.Write(bytes, 0, bytes.Length);
            res.Close();
        }

        // SECURITY-FIX F-02: 32-byte cryptographically random session token (hex).
        private static string GenerateSessionToken()
        {
            byte[] tokenBytes = new byte[32];
            using (var rng = new System.Security.Cryptography.RNGCryptoServiceProvider())
            {
                rng.GetBytes(tokenBytes);
            }
            return BitConverter.ToString(tokenBytes).Replace("-", "").ToLowerInvariant();
        }

        // SECURITY-FIX F-15: constant-time string comparison (.NET Framework 4.7.2 has no
        // CryptographicOperations.FixedTimeEquals). Avoids leaking the bearer token through
        // response-timing differences on the /api/action gate.
        private static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null) return false;
            int diff = a.Length ^ b.Length;
            int n = Math.Min(a.Length, b.Length);
            for (int i = 0; i < n; i++)
            {
                diff |= a[i] ^ b[i];
            }
            return diff == 0;
        }

        // SECURITY-FIX F-02: rotate the bearer token once it is older than the interval. The
        // dashboard never consumes the HTTP token (it uses the trusted WebView2 postMessage
        // channel where WebUiHost re-pushes the current token after each navigation), so this
        // cannot break the UI; it only bounds the usefulness of any observed token.
        private static string EnsureFreshToken()
        {
            lock (AuthThrottleLock)
            {
                if (string.IsNullOrEmpty(_sessionToken) ||
                    (DateTime.UtcNow - _sessionTokenIssuedUtc) >= TokenRotationInterval)
                {
                    _sessionToken = GenerateSessionToken();
                    _sessionTokenIssuedUtc = DateTime.UtcNow;
                }
                return _sessionToken;
            }
        }

        // SECURITY-FIX (regression hardening): logging must never be able to abort request
        // handling. A throw from CWLog inside a reject path used to escape to the outer catch,
        // which closed the connection WITHOUT sending any HTTP response — clients observed a
        // connection failure (probe code -1) instead of the intended 403.
        private static void SafeWarn(string category, string message)
        {
            try { CWLog.Warn(category, message); } catch { }
        }

        private static void HandleRequest(HttpListenerContext ctx)
        {
            try
            {
                var req = ctx.Request;
                var res = ctx.Response;

                string method = (req.HttpMethod ?? "").ToUpperInvariant();
                if (method != "GET" && method != "POST" && method != "OPTIONS")
                {
                    res.AddHeader("Allow", "GET, POST, OPTIONS");
                    SendJsonResponse(res, 405, "{\"ok\":false,\"error\":\"Method Not Allowed\"}");
                    return;
                }

                string origin = req.Headers["Origin"];
                string referer = req.Headers["Referer"];
                string secFetchSite = req.Headers["Sec-Fetch-Site"];
                string path = req.Url.AbsolutePath.ToLowerInvariant();
                bool isStateAltering = (method == "POST" && path == "/api/action");

                if (string.Equals(secFetchSite, "cross-site", StringComparison.OrdinalIgnoreCase))
                {
                    SafeWarn("LocalWebBridge", "Blocked untrusted cross-origin request via Sec-Fetch-Site: " + secFetchSite);
                    SendJsonResponse(res, 403, "{\"ok\":false,\"error\":\"Forbidden: Untrusted cross-site request\"}");
                    return;
                }

                bool hasOrigin = !string.IsNullOrEmpty(origin);
                bool hasReferer = !string.IsNullOrEmpty(referer);

                if (hasOrigin && !IsTrustedOrigin(origin, false))
                {
                    SafeWarn("LocalWebBridge", "Blocked untrusted Origin: " + origin);
                    SendJsonResponse(res, 403, "{\"ok\":false,\"error\":\"Forbidden: Untrusted Origin\"}");
                    return;
                }

                if (hasReferer && !IsTrustedReferer(referer, false))
                {
                    SafeWarn("LocalWebBridge", "Blocked untrusted Referer: " + referer);
                    SendJsonResponse(res, 403, "{\"ok\":false,\"error\":\"Forbidden: Untrusted Referer\"}");
                    return;
                }

                // SEC-04: Do NOT allow empty origin/referer blindly for state-altering requests (POST /api/action)
                if (isStateAltering && !hasOrigin && !hasReferer)
                {
                    SafeWarn("LocalWebBridge", "Blocked state-altering request without Origin or Referer.");
                    SendJsonResponse(res, 403, "{\"ok\":false,\"error\":\"Forbidden: Origin or Referer header required for state-altering requests\"}");
                    return;
                }

                if (hasOrigin && IsTrustedOrigin(origin, false))
                {
                    res.AddHeader("Access-Control-Allow-Origin", origin);
                }
                else
                {
                    res.AddHeader("Access-Control-Allow-Origin", "http://127.0.0.1:" + Port);
                }
                res.AddHeader("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
                res.AddHeader("Access-Control-Allow-Headers", "Content-Type, X-Requested-With, X-ClearWin-Token");

                if (method == "OPTIONS")
                {
                    res.StatusCode = 204;
                    res.Close();
                    return;
                }

                if (path == "/api/metrics")
                {
                    if (method != "GET")
                    {
                        res.AddHeader("Allow", "GET");
                        SendJsonResponse(res, 405, "{\"ok\":false,\"error\":\"Method Not Allowed: use GET\"}");
                        return;
                    }

                    string json = WebUiHost.LatestMetricsJson ?? "{\"type\":\"metrics\",\"cpu\":0,\"ram\":0,\"gpu\":0,\"disk\":0,\"temp\":0,\"health\":100,\"mode\":\"AutoPilot\",\"online\":true}";
                    SendJsonResponse(res, 200, json);
                    return;
                }

                if (path == "/api/action")
                {
                    if (method != "POST")
                    {
                        res.AddHeader("Allow", "POST");
                        SendJsonResponse(res, 405, "{\"ok\":false,\"error\":\"Method Not Allowed: use POST\"}");
                        return;
                    }

                    // SECURITY-FIX F-15: throttle repeated failed authentications before spending
                    // any work: after AUTH_FAIL_LIMIT failures in 60s, cool the endpoint down 60s.
                    lock (AuthThrottleLock)
                    {
                        DateTime nowUtc = DateTime.UtcNow;
                        if (nowUtc < _authCooldownUntilUtc)
                        {
                            SendJsonResponse(res, 429, "{\"ok\":false,\"error\":\"Too many failed authentications; cooldown active\"}");
                            return;
                        }
                        if ((nowUtc - _authFailWindowStartUtc).TotalSeconds > 60)
                        {
                            _authFailWindowStartUtc = nowUtc;
                            _authFailCount = 0;
                        }
                    }

                    // SEC-04: Enforce X-ClearWin-Token header on POST /api/action
                    // SECURITY-FIX F-02/F-15: the compared token is the freshly rotated one and the
                    // comparison is constant-time.
                    string currentToken = EnsureFreshToken();
                    string tokenHeader = req.Headers["X-ClearWin-Token"];
                    bool tokenOk = !string.IsNullOrEmpty(currentToken) &&
                                   !string.IsNullOrEmpty(tokenHeader) &&
                                   FixedTimeEquals(currentToken, tokenHeader);
                    if (!tokenOk)
                    {
                        lock (AuthThrottleLock)
                        {
                            _authFailCount++;
                            if (_authFailCount >= AUTH_FAIL_LIMIT)
                            {
                                _authCooldownUntilUtc = DateTime.UtcNow.AddSeconds(60);
                                _authFailCount = 0;
                            }
                        }
                        SafeWarn("LocalWebBridge", "Blocked /api/action request due to missing or invalid X-ClearWin-Token.");
                        SendJsonResponse(res, 403, "{\"ok\":false,\"error\":\"Forbidden: Invalid or missing X-ClearWin-Token\"}");
                        return;
                    }

                    string contentType = req.ContentType ?? "";
                    if (!contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
                    {
                        SendJsonResponse(res, 415, "{\"ok\":false,\"error\":\"Unsupported Media Type: expected application/json\"}");
                        return;
                    }

                    if (req.ContentLength64 > 16384)
                    {
                        SendJsonResponse(res, 413, "{\"ok\":false,\"error\":\"Payload Too Large\"}");
                        return;
                    }
                    string body = "";
                    using (var reader = new StreamReader(req.InputStream, req.ContentEncoding))
                    {
                        char[] buf = new char[16384];
                        int read = reader.ReadBlock(buf, 0, buf.Length);
                        if (!reader.EndOfStream)
                        {
                            SendJsonResponse(res, 413, "{\"ok\":false,\"error\":\"Payload Too Large\"}");
                            return;
                        }
                        body = new string(buf, 0, read);
                    }

                    string action = null;
                    if (!string.IsNullOrEmpty(body))
                    {
                        int aIdx = body.IndexOf("\"action\"");
                        if (aIdx >= 0)
                        {
                            int colon = body.IndexOf(':', aIdx);
                            int quote1 = body.IndexOf('"', colon);
                            int quote2 = quote1 >= 0 ? body.IndexOf('"', quote1 + 1) : -1;
                            if (quote1 >= 0 && quote2 > quote1)
                            {
                                action = body.Substring(quote1 + 1, quote2 - quote1 - 1);
                            }
                        }
                    }

                    if (string.IsNullOrEmpty(action))
                    {
                        SendJsonResponse(res, 400, "{\"ok\":false,\"error\":\"Missing action in JSON payload\"}");
                        return;
                    }

                    if (IsSensitiveBridgeAction(action))
                    {
                        SafeWarn("LocalWebBridge", "Blocked sensitive action via HTTP bridge: " + action);
                        SendJsonResponse(res, 403, "{\"ok\":false,\"error\":\"Sensitive system operations are forbidden via LocalWebBridge\"}");
                        return;
                    }

                    if (!WebUiHost.IsActionAllowed(action))
                    {
                        SendJsonResponse(res, 400, "{\"ok\":false,\"error\":\"Disallowed action\"}");
                        return;
                    }

                    if (_mainWindow != null)
                    {
                        _mainWindow.Dispatcher.BeginInvoke(new Action(() => _mainWindow.HandleWebUiAction(action)));
                    }

                    string safeAction = action.Replace("\"", "\\\"");
                    SendJsonResponse(res, 200, "{\"ok\":true,\"status\":\"ok\",\"action\":\"" + safeAction + "\"}");
                    return;
                }

                if (path.StartsWith("/api/"))
                {
                    SendJsonResponse(res, 404, "{\"ok\":false,\"error\":\"Unknown API endpoint\"}");
                    return;
                }

                if (method != "GET")
                {
                    res.AddHeader("Allow", "GET");
                    SendJsonResponse(res, 405, "{\"ok\":false,\"error\":\"Method Not Allowed: static assets require GET\"}");
                    return;
                }

                string devWebRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "Resources", "WebUI"));
                string binWebRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "WebUI"));
                string webRoot = (Directory.Exists(devWebRoot) && File.Exists(Path.Combine(devWebRoot, "index.html"))) ? devWebRoot : binWebRoot;

                // SEC-08: Ensure webRoot ends with DirectorySeparatorChar before StartsWith check
                if (!webRoot.EndsWith(Path.DirectorySeparatorChar.ToString()))
                {
                    webRoot += Path.DirectorySeparatorChar;
                }

                string localFile = (path == "/" || string.IsNullOrEmpty(path)) ? "index.html" : path.TrimStart('/');
                string filePath = Path.GetFullPath(Path.Combine(webRoot, localFile));

                if (!filePath.StartsWith(webRoot, StringComparison.OrdinalIgnoreCase))
                {
                    SendJsonResponse(res, 403, "{\"ok\":false,\"error\":\"Forbidden: Path traversal blocked\"}");
                    return;
                }

                if (File.Exists(filePath))
                {
                    byte[] bytes = File.ReadAllBytes(filePath);
                    if (filePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                    {
                        res.ContentType = "text/html; charset=utf-8";
                        // SECURITY-FIX F-02: the session token is NEVER injected into served HTML.
                        // Previously any local process could simply GET / and harvest
                        // window.__clearWinToken, then abuse POST /api/action (UAC spam, audit-log
                        // exfiltration, window:close DoS). The token is delivered exclusively
                        // through the trusted WebView2 channel (WebUiHost pushes it to the page
                        // after navigation), and the dashboard itself never reads it over HTTP.
                    }
                    else if (filePath.EndsWith(".js", StringComparison.OrdinalIgnoreCase)) res.ContentType = "application/javascript; charset=utf-8";
                    else if (filePath.EndsWith(".css", StringComparison.OrdinalIgnoreCase)) res.ContentType = "text/css; charset=utf-8";
                    else if (filePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) res.ContentType = "image/svg+xml";
                    else res.ContentType = "application/octet-stream";
                    res.ContentLength64 = bytes.Length;
                    res.OutputStream.Write(bytes, 0, bytes.Length);
                    res.Close();
                    return;
                }

                SendJsonResponse(res, 404, "{\"ok\":false,\"error\":\"File Not Found\"}");
            }
            catch (Exception ex)
            {
                try { CWLog.Error("WebBridge.HandleRequest", ex); } catch { }
                // SECURITY-FIX (regression hardening): never drop the connection without a
                // response. If handling failed before any status was written (e.g. a logging
                // or serialization throw on a reject path), answer with an explicit 500 so the
                // client observes a real HTTP error instead of a connection failure. If the
                // response was already sent/closed, the write below throws and is ignored.
                try
                {
                    ctx.Response.StatusCode = 500;
                    ctx.Response.ContentType = "application/json; charset=utf-8";
                    byte[] errBytes = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"Internal bridge error\"}");
                    ctx.Response.ContentLength64 = errBytes.Length;
                    ctx.Response.OutputStream.Write(errBytes, 0, errBytes.Length);
                    ctx.Response.Close();
                }
                catch { }
            }
        }
    }
}
