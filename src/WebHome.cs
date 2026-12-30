using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

// Web-based Home for Quiet Home: hosts a page (Glasshouse home port) in a NUI WebView
// and serves it plus a small /api shim from an HttpListener on 127.0.0.1 inside this
// same process (same package -> no Smack loopback block).
public static class WebHomeServer
{
    public static int Port { get; private set; } = 8131;
    static HttpListener listener;
    static string root;
    public static string LastError = "";
    public static Func<string, string, string, (int status, string type, byte[] body)> ApiHandler; // (method, path+query, body)

    public static bool Start(string webRoot)
    {
        if (listener != null) return true;
        root = webRoot.TrimEnd('/') + "/";
        // Tizen can run two instances of the app (Home key and app_launcher); the
        // second takes the next free port instead of failing.
        for (int p = 8131; p <= 8139; p++)
        {
            try
            {
                var l = new HttpListener();
                l.Prefixes.Add("http://127.0.0.1:" + p + "/");
                l.Start();
                listener = l; Port = p;
                Task.Run(Loop);
                StartCamPorts();
                DebugLog.Info("Web", "listening on " + Port);
                return true;
            }
            catch (Exception ex) { LastError = ex.GetType().Name + ": " + ex.Message; DebugLog.Info("Web", "port " + p + " busy: " + ex.Message); }
        }
        DebugLog.Warn("Web", "listener failed: " + LastError); listener = null; return false;
    }

    // Chromium opens at most 6 connections per host:port, and every live camera holds one.
    // Each camera tile and each full-screen lens therefore gets its own port (8151-8156), serving only /api/qh/cam.
    public static int CamPortBase = 8151;
    static void StartCamPorts()
    {
        for (int i = 0; i < 6; i++)
        {
            try
            {
                var l = new HttpListener();
                l.Prefixes.Add("http://127.0.0.1:" + (CamPortBase + i) + "/");
                l.Start();
                Task.Run(async () =>
                {
                    while (l.IsListening)
                    {
                        HttpListenerContext ctx;
                        try { ctx = await l.GetContextAsync().ConfigureAwait(false); } catch { break; }
                        if (ctx.Request.Url.AbsolutePath != "/api/qh/cam") { try { ctx.Response.StatusCode = 404; ctx.Response.Close(); } catch { } continue; }
                        _ = Task.Run(() => Handle(ctx));
                    }
                });
            }
            catch (Exception ex) { DebugLog.Info("Web", "camera port " + (CamPortBase + i) + " busy: " + ex.Message); }
        }
    }

    static async Task Loop()
    {
        while (listener != null && listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => Handle(ctx));
        }
    }

    static readonly Dictionary<string, string> Mime = new Dictionary<string, string>
    {
        [".html"] = "text/html; charset=utf-8", [".js"] = "application/javascript; charset=utf-8", [".css"] = "text/css; charset=utf-8",
        [".json"] = "application/json; charset=utf-8", [".svg"] = "image/svg+xml", [".png"] = "image/png", [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg", [".webp"] = "image/webp", [".woff2"] = "font/woff2", [".woff"] = "font/woff", [".ttf"] = "font/ttf",
        [".mp4"] = "video/mp4", [".wav"] = "audio/wav", [".mp3"] = "audio/mpeg",
    };

    static void Handle(HttpListenerContext ctx)
    {
        var req = ctx.Request; var res = ctx.Response;
        try
        {
            string path = req.Url.AbsolutePath;
            res.Headers["Cache-Control"] = "no-store";
            if (path == "/api/qh/cam")
            {
                string stream = req.QueryString["s"] ?? "";
                if (stream.Length == 0 || stream.Length > 64) { res.StatusCode = 400; return; }
                HaCams.Serve(stream, req.QueryString["m"] ?? "tile", res);   // blocks until the page drops the image
                return;
            }
            if (path.StartsWith("/api/"))
            {
                string body = "";
                if (req.HasEntityBody) using (var sr = new StreamReader(req.InputStream, Encoding.UTF8)) body = sr.ReadToEnd();
                var r = ApiHandler != null ? ApiHandler(req.HttpMethod, req.Url.PathAndQuery, body) : (404, "application/json", Encoding.UTF8.GetBytes("{\"ok\":false}"));
                res.StatusCode = r.Item1; res.ContentType = r.Item2;
                res.OutputStream.Write(r.Item3, 0, r.Item3.Length);
            }
            else
            {
                if (path == "/") path = "/home.html";
                string rel = Uri.UnescapeDataString(path).TrimStart('/').Replace("..", "");
                string file = System.IO.Path.Combine(root, rel);
                if (!File.Exists(file)) { res.StatusCode = 404; }
                else
                {
                    string ext = System.IO.Path.GetExtension(file).ToLowerInvariant();
                    res.ContentType = Mime.TryGetValue(ext, out var m) ? m : "application/octet-stream";
                    byte[] data = File.ReadAllBytes(file);
                    res.ContentLength64 = data.Length;
                    res.OutputStream.Write(data, 0, data.Length);
                }
            }
        }
        catch (Exception ex) { try { res.StatusCode = 500; } catch { } DebugLog.Warn("Web", "request failed: " + ex.Message); }
        finally
        {
            try { res.OutputStream.Close(); } catch { }
            try { File.AppendAllText("/tmp/quiet-home-web.log", DateTime.Now.ToString("HH:mm:ss.fff") + " " + req.HttpMethod + " " + req.Url.PathAndQuery + " " + res.StatusCode + "\n"); } catch { }
        }
    }
}

public sealed class WebHomeView
{
    public WebView View;
    public string LastConsole = "";

    public WebHomeView(int w, int h, string url)
    {
        View = new WebView
        {
            Position2D = new Position2D(0, 0),
            Size2D = new Size2D(w, h),
            Focusable = true,
        };
        try { View.UserAgent = (View.UserAgent ?? "") + " QuietHome/1.0 Tizen"; } catch { }
        View.LoadUrl(url);
    }

    public void Focus()
    {
        try { FocusManager.Instance.SetCurrentFocusView(View); } catch (Exception ex) { DebugLog.Warn("Web", "focus failed", ex); }
    }

    public void Eval(string js)
    {
        try { View.EvaluateJavaScript(js); } catch (Exception ex) { DebugLog.Warn("Web", "eval failed", ex); }
    }
}

// Second listener on the IoT network (port 8140), for the Fire TV's key relay and Home Assistant.
// Every request must carry the shared key (header X-QH-Key or ?key=), taken from quiet-home-ha.json "lan_key".
// Only /api/qh/* paths are served here; the Glasshouse page API stays on 127.0.0.1.
public static class LanApi
{
    public const int Port = 8140;
    static HttpListener listener;
    public static string Key = "";
    public static Func<string, string, string> Handler; // (path, body) -> json, runs on the listener thread
    public static string WebRoot;                        // folder with the phone web page (admin/index.html)
    public static Func<string, string, (int, string, byte[])?> BinHandler; // (path, query) -> image etc., or null

    public static void Start()
    {
        if (listener != null || string.IsNullOrEmpty(Key) || Key.Length < 16) { if (string.IsNullOrEmpty(Key)) DebugLog.Info("Lan", "no lan_key, LAN API off"); return; }
        try
        {
            var l = new HttpListener();
            l.Prefixes.Add("http://*:" + Port + "/");
            l.Start();
            listener = l;
            Task.Run(Loop);
            DebugLog.Info("Lan", "listening on " + Port);
        }
        catch (Exception ex)
        {
            listener = null;
            // after a hand-over the old copy may still hold the port for a moment
            if (++startTries <= 10) { DebugLog.Info("Lan", "port " + Port + " busy, retry " + startTries); Task.Delay(1000).ContinueWith(_ => Start()); }
            else DebugLog.Info("Lan", "port " + Port + " not available: " + ex.Message);
        }
    }
    static int startTries;

    static async Task Loop()
    {
        while (listener != null && listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => Handle(ctx));
        }
    }

    static bool SameKey(string a, string b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        int d = 0; for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[i];
        return d == 0;
    }

    static void Handle(HttpListenerContext ctx)
    {
        var req = ctx.Request; var res = ctx.Response;
        int status = 200; string json;
        try
        {
            string path = req.Url.AbsolutePath;
            string key = req.Headers["X-QH-Key"] ?? req.QueryString["key"];
            if (req.HttpMethod == "GET" && (path == "/" || path == "/index.html") && WebRoot != null)
            {
                // the phone page itself holds no data, so it is served without the key
                string f = System.IO.Path.Combine(WebRoot, "index.html");
                if (File.Exists(f)) { Send(res, 200, "text/html; charset=utf-8", File.ReadAllBytes(f), true); return; }
                status = 404; json = "{\"ok\":false}";
            }
            else if (!path.StartsWith("/api/qh/")) { status = 404; json = "{\"ok\":false}"; }
            else if (!SameKey(key, Key)) { status = 401; json = "{\"ok\":false,\"error\":\"key\"}"; }
            else
            {
                (int, string, byte[])? bin = null;
                if (BinHandler != null && path.StartsWith("/api/qh/web/")) bin = BinHandler(path, req.Url.Query);
                if (bin.HasValue) { Send(res, bin.Value.Item1, bin.Value.Item2, bin.Value.Item3, true); return; }
                string body = "";
                if (req.HasEntityBody) using (var sr = new StreamReader(req.InputStream, Encoding.UTF8)) body = sr.ReadToEnd();
                json = Handler != null ? Handler(path, body) : "{\"ok\":false}";
            }
        }
        catch (Exception ex) { status = 500; json = "{\"ok\":false}"; DebugLog.Warn("Lan", "request failed: " + ex.Message); }
        Send(res, status, "application/json", Encoding.UTF8.GetBytes(json), false);
    }

    static void Send(HttpListenerResponse res, int status, string type, byte[] data, bool noCache)
    {
        try
        {
            res.StatusCode = status; res.ContentType = type; res.ContentLength64 = data.Length;
            if (noCache) res.Headers["Cache-Control"] = "no-store";
            res.OutputStream.Write(data, 0, data.Length);
        }
        catch { }
        finally { try { res.OutputStream.Close(); } catch { } }
    }
}
