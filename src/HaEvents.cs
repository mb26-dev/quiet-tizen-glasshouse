using System;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

// Home Assistant -> TV notifications without any YAML or firewall change in HA:
// Quiet Home connects to HA's WebSocket API with its long-lived token and subscribes to the
// event "quiet_home_notify". A script/automation in HA fires that event with
// {title, message, color, duration}; the data goes straight to TvNotify.
// Reconnects on its own (5 s, doubling up to 2 min); a ping every 60 s detects dead connections.
public static class HaEvents
{
    static bool started;
    public static bool Live;

    public static void Start()
    {
        if (started || !HomeAssistant.Enabled) return;
        started = true;
        Task.Run(Loop);
    }

    static async Task Loop()
    {
        int backoff = 5;
        while (true)
        {
            try
            {
                var cfg = HomeAssistant.Config;
                string url = cfg.Url.TrimEnd('/').Replace("https://", "wss://").Replace("http://", "ws://") + "/api/websocket";
                using (var ws = new ClientWebSocket())
                {
                    using (var cts = new CancellationTokenSource(10000))
                        await ws.ConnectAsync(new Uri(url), cts.Token).ConfigureAwait(false);
                    await Receive(ws, 10000).ConfigureAwait(false); // auth_required
                    await Send(ws, "{\"type\":\"auth\",\"access_token\":" + JsonSerializer.Serialize(cfg.Token) + "}").ConfigureAwait(false);
                    string auth = await Receive(ws, 10000).ConfigureAwait(false);
                    if (auth == null || !auth.Contains("\"auth_ok\"")) throw new Exception("auth failed");
                    await Send(ws, "{\"id\":1,\"type\":\"subscribe_events\",\"event_type\":\"quiet_home_notify\"}").ConfigureAwait(false);
                    DebugLog.Info("HAEvents", "subscribed to quiet_home_notify");
                    Live = true;
                    backoff = 5;
                    // .NET aborts a socket whose receive is cancelled, so receive without timeout and
                    // ping from the side: a dead link makes the send fail, which ends the receive.
                    var pinger = Task.Run(async () =>
                    {
                        int id = 2;
                        while (ws.State == WebSocketState.Open)
                        {
                            await Task.Delay(60000).ConfigureAwait(false);
                            try { await Send(ws, "{\"id\":" + (id++) + ",\"type\":\"ping\"}").ConfigureAwait(false); }
                            catch { try { ws.Abort(); } catch { } break; }
                        }
                    });
                    while (ws.State == WebSocketState.Open)
                    {
                        string msg = await Receive(ws, 0).ConfigureAwait(false);
                        using (var doc = JsonDocument.Parse(msg))
                        {
                            var r = doc.RootElement;
                            if (r.TryGetProperty("type", out var t) && t.GetString() == "event"
                                && r.TryGetProperty("event", out var ev) && ev.TryGetProperty("data", out var data))
                            {
                                TvNotify.Pending = data.GetRawText();
                                DebugLog.Info("HAEvents", "notify event received");
                            }
                        }
                    }
                }
            }
            catch (Exception ex) { Live = false; DebugLog.Info("HAEvents", "connection lost: " + ex.Message); }
            await Task.Delay(backoff * 1000).ConfigureAwait(false);
            backoff = Math.Min(backoff * 2, 120);
        }
    }

    static Task Send(ClientWebSocket ws, string text) =>
        ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, true, CancellationToken.None);

    // timeoutMs 0 = wait without limit; only the handshake uses a timeout
    static async Task<string> Receive(ClientWebSocket ws, int timeoutMs)
    {
        var buf = new byte[16384];
        using (var ms = new MemoryStream())
        using (var cts = timeoutMs > 0 ? new CancellationTokenSource(timeoutMs) : new CancellationTokenSource())
        {
            while (true)
            {
                WebSocketReceiveResult res;
                try { res = await ws.ReceiveAsync(new ArraySegment<byte>(buf), cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { if (ms.Length == 0 && ws.State == WebSocketState.Open) return null; throw; }
                if (res.MessageType == WebSocketMessageType.Close) throw new Exception("closed by HA");
                ms.Write(buf, 0, res.Count);
                if (res.EndOfMessage) return Encoding.UTF8.GetString(ms.ToArray());
            }
        }
    }
}
