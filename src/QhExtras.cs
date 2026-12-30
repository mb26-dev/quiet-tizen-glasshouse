using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

// Status line under the clock and the extra line of the screen saver. Both come from a
// Jinja template in quiet-home-ha.json that Home Assistant renders (POST /api/template),
// one item per line as "icon|text"; empty lines are dropped. Rendered at most every 20 s.
public static class QhExtras
{
    sealed class Cached { public List<object> Items = new List<object>(); public DateTime At = DateTime.MinValue; public bool Busy; }
    static readonly Cached status = new Cached(), saver = new Cached();

    public static object Status() => Get(status, HomeAssistant.Config?.StatusTemplate);
    public static object Saver() => Get(saver, HomeAssistant.Config?.SaverTemplate);

    static object Get(Cached c, string template)
    {
        if (!string.IsNullOrWhiteSpace(template) && !c.Busy && (DateTime.UtcNow - c.At).TotalSeconds > 20)
        {
            c.Busy = true;
            Task.Run(async () =>
            {
                try
                {
                    string text = await HomeAssistant.RenderTemplateAsync(template).ConfigureAwait(false);
                    if (text != null) { lock (c) c.Items = Parse(text); c.At = DateTime.UtcNow; }
                }
                catch (Exception ex) { DebugLog.Info("Extras", "template failed: " + ex.Message); }
                finally { c.Busy = false; }
            });
        }
        lock (c) return new Dictionary<string, object> { ["ok"] = true, ["items"] = new List<object>(c.Items) };
    }

    static List<object> Parse(string text)
    {
        var list = new List<object>();
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            string icon = "dot", t = line;
            int bar = line.IndexOf('|');
            if (bar > 0 && bar < 16) { icon = line.Substring(0, bar).Trim(); t = line.Substring(bar + 1).Trim(); }
            if (t.Length == 0) continue;
            list.Add(new Dictionary<string, object> { ["icon"] = icon, ["text"] = t });
            if (list.Count >= 6) break;
        }
        return list;
    }

    // ---- TV dashboard data: one JSON object rendered by HA from dash_template, kept 15 s
    static string dashJson = null; static DateTime dashAt = DateTime.MinValue; static volatile bool dashBusy;
    public static string DashJson()
    {
        string tpl = HomeAssistant.Config?.DashTemplate;
        if (string.IsNullOrWhiteSpace(tpl)) return "{\"ok\":false,\"error\":\"no dash_template\"}";
        bool stale = (DateTime.UtcNow - dashAt).TotalSeconds > 15;
        if (stale && !dashBusy)
        {
            dashBusy = true;
            var t = Task.Run(async () =>
            {
                try
                {
                    string text = await HomeAssistant.RenderTemplateAsync(tpl).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(text) && text.TrimStart().StartsWith("{"))
                    {
                        using (System.Text.Json.JsonDocument.Parse(text)) { }   // only keep valid JSON
                        dashJson = text; dashAt = DateTime.UtcNow;
                    }
                }
                catch (Exception ex) { DebugLog.Info("Dash", "template failed: " + ex.Message); }
                finally { dashBusy = false; }
            });
            if (dashJson == null) t.Wait(6000);   // first call: wait for the data
        }
        return dashJson == null ? "{\"ok\":false}" : "{\"ok\":true,\"age\":" + (int)(DateTime.UtcNow - dashAt).TotalSeconds + ",\"hist\":" + FuelHist() + ",\"data\":" + dashJson + "}";
    }

    // ---- fuel price: 30 daily means from HA's long-term statistics (WebSocket only), kept 1 h
    static string histJson = "[]"; static DateTime histAt = DateTime.MinValue; static volatile bool histBusy;
    static string FuelHist()
    {
        string id = HomeAssistant.Config?.FuelHistory;
        if (string.IsNullOrWhiteSpace(id) || !HomeAssistant.Enabled) return "[]";
        if ((DateTime.UtcNow - histAt).TotalMinutes > 60 && !histBusy)
        {
            histBusy = true;
            Task.Run(async () =>
            {
                try { var j = await FetchStats(id).ConfigureAwait(false); if (j != null) { histJson = j; histAt = DateTime.UtcNow; } }
                catch (Exception ex) { DebugLog.Info("Dash", "fuel history failed: " + ex.Message); histAt = DateTime.UtcNow.AddMinutes(-50); }
                finally { histBusy = false; }
            });
        }
        return histJson;
    }

    static async Task<string> FetchStats(string id)
    {
        using (var ws = new ClientWebSocket())
        {
            using (var cts = new CancellationTokenSource(8000))
                await ws.ConnectAsync(new Uri(HaCams.WsBase() + "/api/websocket"), cts.Token).ConfigureAwait(false);
            await HaCams.ReceiveText(ws).ConfigureAwait(false);
            await HaCams.SendText(ws, "{\"type\":\"auth\",\"access_token\":" + JsonSerializer.Serialize(HomeAssistant.Config.Token) + "}").ConfigureAwait(false);
            string auth = await HaCams.ReceiveText(ws).ConfigureAwait(false);
            if (auth == null || !auth.Contains("\"auth_ok\"")) throw new Exception("HA auth failed");
            string start = DateTime.UtcNow.AddDays(-30).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            await HaCams.SendText(ws, "{\"id\":1,\"type\":\"recorder/statistics_during_period\",\"start_time\":\"" + start +
                "\",\"statistic_ids\":[" + JsonSerializer.Serialize(id) + "],\"period\":\"day\",\"types\":[\"mean\"]}").ConfigureAwait(false);
            string r = await HaCams.ReceiveText(ws).ConfigureAwait(false);
            try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).ConfigureAwait(false); } catch { }
            var vals = new List<double>();
            using (var doc = JsonDocument.Parse(r))
            {
                var root = doc.RootElement;
                if (!root.TryGetProperty("success", out var ok) || !ok.GetBoolean()) return null;
                if (root.GetProperty("result").TryGetProperty(id, out var rows))
                    foreach (var row in rows.EnumerateArray())
                        if (row.TryGetProperty("mean", out var m) && m.ValueKind == JsonValueKind.Number) vals.Add(Math.Round(m.GetDouble(), 2));
            }
            if (vals.Count > 30) vals = vals.GetRange(vals.Count - 30, 30);
            DebugLog.Info("Dash", "fuel history: " + vals.Count + " days");
            return JsonSerializer.Serialize(vals);
        }
    }

    // ---- icons from HA's www folder, cached for the life of the app
    static readonly Dictionary<string, (byte[], string)> imgCache = new Dictionary<string, (byte[], string)>();
    public static (byte[] data, string type) HaImage(string p)
    {
        if (string.IsNullOrEmpty(p) || !p.StartsWith("/local/icons/") || p.Contains("..") || p.Length > 160) return (null, null);
        lock (imgCache) if (imgCache.TryGetValue(p, out var hit)) return hit;
        try
        {
            var r = HomeAssistant.GetLocalFileAsync(p).GetAwaiter().GetResult();
            if (r.data != null) lock (imgCache) imgCache[p] = r;
            return r;
        }
        catch (Exception ex) { DebugLog.Info("Dash", "image " + p + ": " + ex.Message); return (null, null); }
    }

    public static object Cameras()
    {
        var list = new List<object>();
        if (HomeAssistant.Enabled && HomeAssistant.Config != null)
            foreach (var c in HomeAssistant.Config.Cameras)
                list.Add(new Dictionary<string, object>
                {
                    ["label"] = c.Label ?? "", ["tile"] = c.Tile ?? c.Full ?? "", ["full"] = c.Full ?? c.Tile ?? "", ["full2"] = c.Full2 ?? ""
                });
        return new Dictionary<string, object> { ["ok"] = true, ["cameras"] = list };
    }
}
