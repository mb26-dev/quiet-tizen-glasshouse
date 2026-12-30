using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

// Live cameras for the TV without opening go2rtc's port to the TV network:
// Quiet Home asks Home Assistant (WebSocket API, long-lived token) for a signed path
// to the WebRTC Camera integration's proxy (/api/webrtc/ws), connects there with the
// go2rtc stream name and requests MJPEG. Every binary message is one JPEG; they are
// relayed to the page on 127.0.0.1 as multipart/x-mixed-replace for an <img>.
// Nothing runs unless the camera page is open: closing the <img> ends the relay.
public static class HaCams
{
    sealed class Stat { public int Frames; public long Bytes; public DateTime Since = DateTime.UtcNow; public string Error = ""; }
    static readonly Dictionary<string, Stat> stats = new Dictionary<string, Stat>();
    static readonly object Gate = new object();

    public static object Stats()
    {
        var list = new List<object>();
        lock (Gate)
            foreach (var kv in stats)
            {
                double sec = Math.Max(0.5, (DateTime.UtcNow - kv.Value.Since).TotalSeconds);
                list.Add(new Dictionary<string, object>
                {
                    ["stream"] = kv.Key, ["fps"] = Math.Round(kv.Value.Frames / sec, 1),
                    ["kbs"] = Math.Round(kv.Value.Bytes / 1024.0 / sec, 0), ["error"] = kv.Value.Error
                });
            }
        return new Dictionary<string, object> { ["ok"] = true, ["streams"] = list };
    }

    internal static string WsBase()
    {
        var cfg = HomeAssistant.Config;
        return cfg.Url.TrimEnd('/').Replace("https://", "wss://").Replace("http://", "ws://");
    }

    // One short HA WebSocket session: auth, auth/sign_path, close.
    static async Task<string> SignAsync(string path)
    {
        using (var ws = new ClientWebSocket())
        {
            using (var cts = new CancellationTokenSource(8000))
                await ws.ConnectAsync(new Uri(WsBase() + "/api/websocket"), cts.Token).ConfigureAwait(false);
            await ReceiveText(ws).ConfigureAwait(false);
            await SendText(ws, "{\"type\":\"auth\",\"access_token\":" + JsonSerializer.Serialize(HomeAssistant.Config.Token) + "}").ConfigureAwait(false);
            string auth = await ReceiveText(ws).ConfigureAwait(false);
            if (auth == null || !auth.Contains("\"auth_ok\"")) throw new Exception("HA auth failed");
            await SendText(ws, "{\"id\":1,\"type\":\"auth/sign_path\",\"path\":" + JsonSerializer.Serialize(path) + ",\"expires\":60}").ConfigureAwait(false);
            string r = await ReceiveText(ws).ConfigureAwait(false);
            try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).ConfigureAwait(false); } catch { }
            using (var doc = JsonDocument.Parse(r))
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("success", out var ok) && ok.GetBoolean()
                    && root.TryGetProperty("result", out var res) && res.TryGetProperty("path", out var p))
                    return p.GetString();
                throw new Exception("sign_path refused: " + r);
            }
        }
    }

    /// <summary>Serves GET /api/qh/cam?s=&lt;go2rtc stream&gt; as MJPEG until the page drops the image.</summary>
    public static void Serve(string stream, HttpListenerResponse res) => Serve(stream, "tile", res);
    public static void Serve(string stream, string mode, HttpListenerResponse res)
    {
        Stat st;
        lock (Gate) { st = new Stat(); stats[stream] = st; }
        try
        {
            if (!HomeAssistant.Enabled) throw new Exception("Home Assistant is not configured");
            string tv = HomeAssistant.Config.TvcamUrl;
            if (!string.IsNullOrWhiteSpace(tv)) { ServeDirect(tv.TrimEnd('/') + "/mjpeg?s=" + Uri.EscapeDataString(stream) + "&m=" + (mode == "full" ? "full" : "tile"), stream, res, st); return; }
            string g2 = HomeAssistant.Config.Go2rtcUrl;
            if (!string.IsNullOrWhiteSpace(g2)) { ServeDirect(g2.TrimEnd('/') + "/api/stream.mjpeg?src=" + Uri.EscapeDataString(stream), stream, res, st); return; }
            // HA signs the query too: sign the path with the stream name in it
            string signed = SignAsync("/api/webrtc/ws?url=" + Uri.EscapeDataString(stream)).GetAwaiter().GetResult();
            string url = WsBase() + signed;
            using (var ws = new ClientWebSocket())
            {
                using (var cts = new CancellationTokenSource(8000))
                    ws.ConnectAsync(new Uri(url), cts.Token).GetAwaiter().GetResult();
                SendText(ws, "{\"type\":\"mjpeg\"}").GetAwaiter().GetResult();
                res.StatusCode = 200;
                res.SendChunked = true;
                res.ContentType = "multipart/x-mixed-replace; boundary=qhframe";
                var outp = res.OutputStream;
                var buf = new byte[256 * 1024];
                var frame = new MemoryStream();
                DebugLog.Info("Cams", "stream " + stream + " started");
                while (ws.State == WebSocketState.Open)
                {
                    WebSocketReceiveResult r;
                    using (var cts = new CancellationTokenSource(15000))
                        r = ws.ReceiveAsync(new ArraySegment<byte>(buf), cts.Token).GetAwaiter().GetResult();
                    if (r.MessageType == WebSocketMessageType.Close) throw new Exception("camera proxy closed");
                    if (r.MessageType == WebSocketMessageType.Text)
                    {
                        string txt = Encoding.UTF8.GetString(buf, 0, r.Count);
                        if (txt.Contains("\"error\"")) throw new Exception(txt.Length > 160 ? txt.Substring(0, 160) : txt);
                        continue;
                    }
                    frame.Write(buf, 0, r.Count);
                    if (!r.EndOfMessage) continue;
                    byte[] head = Encoding.ASCII.GetBytes("--qhframe\r\nContent-Type: image/jpeg\r\nContent-Length: " + frame.Length + "\r\n\r\n");
                    outp.Write(head, 0, head.Length);         // throws once the page closed the image
                    frame.Position = 0; frame.CopyTo(outp);
                    outp.Write(new byte[] { 13, 10 }, 0, 2);
                    outp.Flush();
                    lock (Gate) { st.Frames++; st.Bytes += frame.Length; }
                    frame.SetLength(0);
                }
            }
        }
        catch (Exception ex)
        {
            string msg = ex.GetBaseException().Message;
            lock (Gate) st.Error = msg;
            if (!(ex is HttpListenerException) && !(ex.GetBaseException() is HttpListenerException) && !(ex.GetBaseException() is IOException))
                DebugLog.Info("Cams", "stream " + stream + ": " + msg);
            try { if (st.Frames == 0) res.StatusCode = 502; } catch { }
        }
        finally
        {
            double sec = Math.Max(0.5, (DateTime.UtcNow - st.Since).TotalSeconds);
            DebugLog.Info("Cams", "stream " + stream + " ended, " + st.Frames + " frames, " + Math.Round(st.Frames / sec, 1) + " fps");
        }
    }

    // go2rtc's own MJPEG stream, passed through unchanged; frames are counted by their boundary
    static void ServeDirect(string url, string stream, HttpListenerResponse res, Stat st)
    {
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Timeout = 8000; req.ReadWriteTimeout = 15000; req.KeepAlive = false;
        using (var resp = (HttpWebResponse)req.GetResponse())
        using (var src = resp.GetResponseStream())
        {
            res.StatusCode = 200;
            res.SendChunked = true;
            res.ContentType = resp.ContentType;
            var outp = res.OutputStream;
            var buf = new byte[64 * 1024];
            byte[] mark = Encoding.ASCII.GetBytes("image/jpeg");   // go2rtc and ffmpeg (mpjpeg) both send it once per frame
            int matched = 0;
            DebugLog.Info("Cams", "stream " + stream + " started (go2rtc)");
            while (true)
            {
                int n = src.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                outp.Write(buf, 0, n);           // throws once the page closed the image
                outp.Flush();
                int frames = 0;
                for (int i = 0; i < n; i++)
                {
                    if (buf[i] == mark[matched]) { if (++matched == mark.Length) { frames++; matched = 0; } }
                    else matched = buf[i] == mark[0] ? 1 : 0;
                }
                lock (Gate) { st.Frames += frames; st.Bytes += n; }
            }
        }
    }

    static readonly System.Net.Http.HttpClient frameClient = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(8) };
    /// <summary>One JPEG of a go2rtc stream (go2rtc /api/frame.jpeg), or null.</summary>
    public static async Task<byte[]> FrameAsync(string stream)
    {
        string g2 = HomeAssistant.Config?.Go2rtcUrl;
        if (string.IsNullOrWhiteSpace(g2) || string.IsNullOrEmpty(stream)) return null;
        using (var r = await frameClient.GetAsync(g2.TrimEnd('/') + "/api/frame.jpeg?src=" + Uri.EscapeDataString(stream)).ConfigureAwait(false))
            return r.IsSuccessStatusCode ? await r.Content.ReadAsByteArrayAsync().ConfigureAwait(false) : null;
    }

    internal static Task SendText(ClientWebSocket ws, string text) =>
        ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, true, CancellationToken.None);

    internal static async Task<string> ReceiveText(ClientWebSocket ws)
    {
        var buf = new byte[16384];
        using (var ms = new MemoryStream())
        using (var cts = new CancellationTokenSource(8000))
            while (true)
            {
                var r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), cts.Token).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close) throw new Exception("closed by HA");
                ms.Write(buf, 0, r.Count);
                if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.ToArray());
            }
    }
}
